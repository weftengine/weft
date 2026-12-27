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

/// <summary>How replication behaves on a network that is not perfect or a budget that is small: loss and lag, the time between two placements, bandwidth, who is sent what first, and who is sent what at all.</summary>
public sealed class NetworkConditionsTests : IDisposable
{
    private readonly List<Program> _programs = [];

    private Program Make(int tickRate = 30, float delay = 0.1f, int bandwidth = ReplicationSystem.DefaultBandwidth)
    {
        var program = new Program("", tickRate, delay, bandwidth);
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
    public void TwentyPercentLossAndAHundredMillisecondsOfLagStillConverge()
    {
        Program server = Make();
        Program client = Make();
        Connect(server, client);
        Program[] all = With(server, client);
        Assert.True(server.Net.Simulate(100, 0.2f)); // for every connection of the process: both directions
        try
        {
            RunWithLoss(server, client, all);
        }
        finally
        {
            Assert.True(server.Net.Simulate(0, 0));
        }
    }

    private static void RunWithLoss(Program server, Program client, Program[] all)
    {
        var entities = new List<Entity>();
        for (int i = 0; i < 40; i++)
        {
            entities.Add(server.Spawn(new Double3(i, 0, 0), $"E{i}", health: 0));
        }

        // While things are lost and late, the world keeps changing; then it stops, and the client has to arrive at the last of it.
        int frames = 0;
        Pump(() => ++frames > 150, all, paceMilliseconds: 8, seconds: 30, extra: () =>
        {
            for (int i = 0; i < entities.Count; i++)
            {
                server.World.Set(entities[i], new Health { Current = frames + i, Max = 0 });
                server.World.Set(entities[i], Transform.At(new Double3(i, frames * 0.01, 0)));
            }
        });

        Pump(() => entities.All(e =>
        {
            uint id = server.NetIdOf(e);
            Entity copy = client.Find(id);
            return !copy.IsNull && client.World.TryGet(copy, out Health h) && h.Current == server.World.Get<Health>(e).Current && client.World.TryGet(copy, out Transform t) && t.Position == server.World.Get<Transform>(e).Position;
        }), all, paceMilliseconds: 8, seconds: 40);

    }

    [Fact]
    public void UnreliableCallsOnABadNetworkArriveInPartAndNeverTwice()
    {
        Program server = Make();
        Program client = Make();
        Connect(server, client);
        Program[] all = With(server, client);
        var atClient = new List<long>();
        var atServer = new List<long>();
        var reliable = new List<long>();
        client.Replication.On("tick", (_, arguments) => atClient.Add(arguments[0].ToInt64()));
        client.Replication.On("done", (_, arguments) => reliable.Add(arguments[0].ToInt64()));
        server.Replication.On("tick", (_, arguments) => atServer.Add(arguments[0].ToInt64()), fromClients: true);
        Assert.True(server.Net.Simulate(20, 0.2f));
        try
        {
            for (int i = 0; i < 200; i++)
            {
                server.Replication.CallAll("tick", [Value.Int(i)], reliable: false);
                client.Replication.CallServer("tick", [Value.Int(i)], reliable: false);
                if (i % 20 == 0)
                {
                    server.Replication.CallAll("done", [Value.Int(i)]);
                }

                Run(2, all, paceMilliseconds: 2);
            }

            Pump(() => reliable.Count == 10, all, seconds: 30);
            Run(60, all, paceMilliseconds: 2);
        }
        finally
        {
            Assert.True(server.Net.Simulate(0, 0));
        }

        foreach (List<long> arrived in new[] { atClient, atServer })
        {
            Assert.InRange(arrived.Count, 100, 195);
            Assert.Equal(arrived.Count, arrived.Distinct().Count());
        }

        Assert.Equal(Enumerable.Range(0, 10).Select(i => (long)i * 20), reliable);
    }

    [Fact]
    public void AClientThatOwnsNothingSaysWhereItLooksAndWhatIsRelevantLeavesALittleLaterThanItComes()
    {
        Program server = Make();
        Program client = Make();
        Connect(server, client);
        client.Replication.SetFocus(Double3.Zero);
        Program[] all = With(server, client);
        Run(30, all);
        Entity crate = server.Spawn(new Double3(49, 0, 0), "Crate");
        server.World.Set(crate, new Replicated { Relevance = 50 });
        uint id = server.NetIdOf(crate);
        Pump(() => !client.Find(id).IsNull, all);

        server.World.Set(crate, Transform.At(new Double3(53, 0, 0))); // within a tenth more than the distance: it stays
        Run(30, all);
        Assert.False(client.Find(id).IsNull);
        server.World.Set(crate, Transform.At(new Double3(57, 0, 0)));
        Pump(() => client.Find(id).IsNull, all);
        server.World.Set(crate, Transform.At(new Double3(53, 0, 0))); // not near enough to come back
        Run(30, all);
        Assert.True(client.Find(id).IsNull);
        server.World.Set(crate, Transform.At(new Double3(49, 0, 0)));
        Pump(() => !client.Find(id).IsNull, all);

        client.Replication.SetFocus(new Double3(500, 0, 0));
        Pump(() => client.Find(id).IsNull, all);
    }

    [Fact]
    public void TheStatisticsOfASessionSayWhatItCostsAndHolds()
    {
        Program server = Make();
        Program client = Make();
        Assert.Null(server.Replication.Stats());
        Connect(server, client);
        Program[] all = With(server, client);
        var entities = new List<Entity>();
        for (int i = 0; i < 5; i++)
        {
            entities.Add(server.Spawn(new Double3(i, 0, 0), $"E{i}"));
        }

        int frame = 0;
        // Until the transport has measured its rates, which takes it a few seconds.
        Pump(() => ++frame > 90 && server.Replication.Stats()!.Peers[0].BytesOutPerSecond > 0 && client.Replication.Stats()!.Peers[0].BytesInPerSecond > 0
            && server.Replication.Stats()!.Peers[0].SnapshotBytesPerSecond > 0 && client.Replication.Stats()!.Peers[0].SnapshotBytesPerSecond > 0, all, paceMilliseconds: 8, seconds: 40, extra: () =>
        {
            foreach (Entity entity in entities)
            {
                server.World.Set(entity, Transform.At(new Double3(frame * 0.1, 0, 0)));
            }
        });

        ReplicationStats host = server.Replication.Stats()!;
        ReplicationStats joined = client.Replication.Stats()!;
        Assert.True(host.IsServer);
        Assert.False(joined.IsServer);
        Assert.Equal(30, joined.TickRate);
        ReplicationPeerStats toClient = Assert.Single(host.Peers);
        ReplicationPeerStats fromServer = Assert.Single(joined.Peers);
        Assert.Equal(5, toClient.Entities);
        Assert.Equal(5, fromServer.Entities);
        Assert.InRange(toClient.SnapshotBytes, 20, 2000);
        Assert.InRange(fromServer.SnapshotBytes, 20, 2000);
        Assert.True(toClient.SnapshotBytesPerSecond > 100);
        Assert.True(fromServer.SnapshotBytesPerSecond > 100);
        Assert.True(toClient.BytesOutPerSecond > 0);
        Assert.True(fromServer.BytesInPerSecond > 0);
        Assert.InRange(toClient.PingMilliseconds, 0, 500);
        Assert.InRange(fromServer.InterpolationBufferSeconds, 0.001f, 1f);
        Assert.Equal(0, toClient.Waiting);
    }

    [Fact]
    public void AComponentRemovedBeforeTheClientConfirmedTheEntityIsRemovedThereToo()
    {
        Program server = Make();
        Program client = Make();
        Connect(server, client);
        Entity entity = server.Spawn(Double3.Zero);
        server.World.Add<Marker>(entity);
        uint netId = server.NetIdOf(entity);

        // The client takes the spawn and says so (records are sent only after that). Then the server, on its own, sends the entity whole, and again without its marker:
        // the client has confirmed none of them, so none has a baseline, and it takes the first (with the marker) before the last.
        Pump(() => client.Find(netId) is { IsNull: false }, With(server, client));
        System.Threading.Thread.Sleep(20);
        Run(10, [server]);
        server.World.Remove<Marker>(entity);
        Run(10, [server]);

        Run(30, With(server, client));
        Assert.False(client.World.Has<Marker>(client.Find(netId)));
        Assert.True(client.World.Has<Health>(client.Find(netId)));
    }

    [Fact]
    public void AClientIsNotDroppedForAHelloThatTookManySecondsOfGameTime()
    {
        Program server = Make();
        Program client = Make();
        int port = server.Replication.Host(0);
        Assert.True(client.Replication.Join($"127.0.0.1:{port}"));

        // Long frames on the server while the client has not said hello yet (a machine that is busy): only real time counts against a hello.
        Run(30, [server], dt: 1f);
        Pump(() => server.Replication.Connections.Count == 1 && client.Replication.Connections.Count == 1, With(server, client));
    }

    [Fact]
    public void OnALossyNetworkTheOtherSideHearsOfALeaveAtOnce()
    {
        for (int round = 0; round < 8; round++)
        {
            bool serverLeaves = round % 2 == 0;
            Program server = Make();
            Program client = Make();
            Connect(server, client);
            string? reason = null;
            (serverLeaves ? client : server).Replication.Left.Connect((_, text) => reason = text);
            Assert.True(server.Net.Simulate(0, 0.3f));
            try
            {
                (serverLeaves ? server : client).Replication.Leave();

                // The library's close is one packet, and the side that lost it would wait for its next keep-alive (ten seconds and more): the goodbye is sent until it arrives.
                Pump(() => reason is not null, With(server, client), seconds: 5);
            }
            finally
            {
                Assert.True(server.Net.Simulate(0, 0));
            }

            Assert.Equal(serverLeaves ? "The server closed the session." : "Left the session.", reason);
        }
    }

    [Fact]
    public void SimulateRefusesWhatIsOutOfRange()
    {
        Program server = Make();
        Assert.False(server.Net.Simulate(-1, 0));
        Assert.False(server.Net.Simulate(10, 1.5f));
        Assert.False(server.Net.Simulate(10, float.NaN));
        Assert.True(server.Net.Simulate(0, 0));
        using var inactive = NetSystem.CreateInactive();
        Assert.False(inactive.Simulate(10, 0));
    }

    [Fact]
    public void TheTickRateIsTheServersWhateverTheFrameRateIs()
    {
        Program server = Make();
        Assert.True(server.Replication.Host(0) > 0);
        foreach (float dt in new[] { 1f / 10f, 1f / 30f, 1f / 144f, 1f / 500f })
        {
            long before = server.Replication.Tick;
            int frames = (int)Math.Round(1f / dt);
            for (int i = 0; i < frames; i++)
            {
                server.Step(dt);
            }

            Assert.InRange(server.Replication.Tick - before, 29, 31);
        }

        server.Replication.Leave();
        server.Replication.TickRate = 60;
        Assert.Equal(60, server.Replication.TickRate);
        Assert.True(server.Replication.Host(0) > 0);
        server.Replication.TickRate = 10; // part of the session: not while it runs
        Assert.Equal(60, server.Replication.TickRate);
    }

    [Fact]
    public void ADelayedClientShowsAMovingEntitySmoothlyAndBehindByTheDelay()
    {
        Program server = Make();
        Program client = Make();
        Connect(server, client);
        Entity mover = server.Spawn(Double3.Zero);
        uint id = server.NetIdOf(mover);
        Program[] all = With(server, client);
        const double speed = 10; // metres a second
        const float dt = 1f / 60f;

        var shown = new List<double>();
        var behind = new List<double>();
        void Move()
        {
            double x = server.Replication.ServerTime * speed;
            server.World.Set(mover, Transform.At(new Double3(x, 0, 0)));
            Entity copy = client.Find(id);
            if (!copy.IsNull && client.World.TryGet(copy, out Transform t) && t.Position.X > 0)
            {
                shown.Add(t.Position.X);
                behind.Add(x - t.Position.X);
            }
        }

        Pump(() => shown.Count > 240, all, dt, seconds: 30, extra: Move);

        // Never backwards, and never a step much longer than a frame of movement: a client at 60 frames a second shows 10/60 metres a frame.
        double expectedStep = speed * dt;
        for (int i = 1; i < shown.Count; i++)
        {
            double step = shown[i] - shown[i - 1];
            Assert.True(step >= -1e-9, $"moved back by {-step} at frame {i}");
            Assert.True(step <= expectedStep * 3, $"a jump of {step} at frame {i} (a frame is {expectedStep})");
        }

        // It is behind the server by the delay, as the clock of its snapshots reads: 100 ms of a 10 m/s mover is a metre, plus what is between a tick and its use.
        double lag = behind.Skip(behind.Count / 2).Average();
        Assert.InRange(lag, 0.6, 2.2);
        Assert.Equal(0.1, client.Replication.InterpolationDelay, 6);
    }

    [Fact]
    public void WhatIsMarkedNoInterpolationIsShownAsItArrives()
    {
        Program server = Make();
        Program client = Make();
        Connect(server, client);
        Entity smooth = server.Spawn(Double3.Zero);
        Entity jumpy = server.Spawn(Double3.Zero);
        server.World.Set(jumpy, new Replicated { NoInterpolation = true });
        uint smoothId = server.NetIdOf(smooth);
        uint jumpyId = server.NetIdOf(jumpy);
        const float dt = 1f / 120f;

        var smoothSteps = new List<double>();
        var jumpySteps = new List<double>();
        double lastSmooth = double.NaN;
        double lastJumpy = double.NaN;
        int frames = 0;
        Pump(() => ++frames > 360, With(server, client), dt, seconds: 30, extra: () =>
        {
            double x = server.Replication.ServerTime * 10;
            server.World.Set(smooth, Transform.At(new Double3(x, 0, 0)));
            server.World.Set(jumpy, Transform.At(new Double3(x, 0, 0)));
            if (frames > 180 && client.World.TryGet(client.Find(smoothId), out Transform s) && client.World.TryGet(client.Find(jumpyId), out Transform j))
            {
                if (!double.IsNaN(lastSmooth) && s.Position.X != lastSmooth)
                {
                    smoothSteps.Add(s.Position.X - lastSmooth);
                }

                if (!double.IsNaN(lastJumpy) && j.Position.X != lastJumpy)
                {
                    jumpySteps.Add(j.Position.X - lastJumpy);
                }

                lastSmooth = s.Position.X;
                lastJumpy = j.Position.X;
            }
        });

        Assert.NotEmpty(jumpySteps);
        Assert.True(jumpySteps.Min() > 0.25, $"the shortest step of the jumpy one was {jumpySteps.Min()}"); // a tick of 10 m/s is a third of a metre
        Assert.True(smoothSteps.Average() < 0.1, $"the smooth one moved {smoothSteps.Average()} a frame"); // 10 m/s at 120 frames a second is 0.083
    }

    [Fact]
    public void TheBandwidthBudgetIsKeptAndTheNearerEntitiesAreSentFirst()
    {
        const int budget = 20_000;
        Program server = Make(bandwidth: budget);
        Program client = Make();
        Connect(server, client);

        // The client's own entity is at the origin; 300 others are at 1 to 300 metres, and every one of them changes at every tick.
        Entity player = server.Spawn(Double3.Zero, "Player");
        server.World.Set(player, new Replicated { Owner = client.Replication.LocalNumber });
        var entities = new List<Entity>();
        for (int i = 1; i <= 300; i++)
        {
            Entity e = server.Spawn(new Double3(i, 0, 0), $"E{i}");
            server.World.Set(e, new Counter());
            entities.Add(e);
        }

        Program[] all = With(server, client);
        void Touch()
        {
            int tick = (int)server.Replication.Tick;
            foreach (Entity e in entities)
            {
                server.World.Set(e, new Counter { Value = tick });
            }
        }

        // First everything is told about, then the budget is what limits.
        Pump(() => entities.All(e => !client.Find(server.NetIdOf(e)).IsNull), all, seconds: 30, extra: Touch);
        Run(180, all);
        ReplicationPeer peer = server.Replication.Connections[0];
        long bytes0 = peer.TotalSnapshotBytes;
        long tick0 = server.Replication.Tick;
        var lag = new double[entities.Count];
        int samples = 0;
        Pump(() => server.Replication.Tick - tick0 >= 90, all, seconds: 30, extra: () =>
        {
            Touch();
            if (server.Replication.Tick - tick0 >= 30)
            {
                for (int i = 0; i < entities.Count; i++)
                {
                    Entity copy = client.Find(server.NetIdOf(entities[i]));
                    lag[i] += server.Replication.Tick - (client.World.TryGet(copy, out Counter c) ? c.Value : 0);
                }

                samples++;
            }
        });

        double seconds = (server.Replication.Tick - tick0) / 30.0;
        double rate = (peer.TotalSnapshotBytes - bytes0) / seconds;
        Assert.True(rate <= budget * 1.2, $"{rate:F0} bytes a second sent, with a budget of {budget}");
        Assert.True(rate >= budget * 0.5, $"{rate:F0} bytes a second sent: the budget was not used");

        double near = lag.Take(30).Average() / samples;
        double far = lag.TakeLast(30).Average() / samples;
        Assert.True(near < far * 0.7, $"the nearest are {near:F1} ticks behind and the farthest {far:F1}");
    }

    [Fact]
    public void AnEntityWithARelevanceIsSentOnlyToThoseWhoseOwnedEntityIsNearEnough()
    {
        Program server = Make();
        Program client = Make();
        Connect(server, client);
        Entity player = server.Spawn(Double3.Zero, "Player");
        server.World.Set(player, new Replicated { Owner = client.Replication.LocalNumber });
        Entity nearby = server.Spawn(new Double3(10, 0, 0), "Nearby");
        server.World.Set(nearby, new Replicated { Relevance = 50 });
        Entity faraway = server.Spawn(new Double3(200, 0, 0), "Faraway");
        server.World.Set(faraway, new Replicated { Relevance = 50 });
        Entity everywhere = server.Spawn(new Double3(900, 0, 0), "Everywhere");
        uint nearbyId = server.NetIdOf(nearby);
        uint farawayId = server.NetIdOf(faraway);
        uint everywhereId = server.NetIdOf(everywhere);
        Program[] all = With(server, client);

        Pump(() => !client.Find(nearbyId).IsNull && !client.Find(everywhereId).IsNull, all);
        Run(30, all);
        Assert.True(client.Find(farawayId).IsNull);

        // The player walks to the far one: it is sent, and the near one is not wanted any more.
        server.World.Set(player, Transform.At(new Double3(180, 0, 0)));
        Pump(() => !client.Find(farawayId).IsNull && client.Find(nearbyId).IsNull, all);
        Assert.False(client.Find(everywhereId).IsNull);
    }

    [Fact]
    public void AnEntityThatLeavesAndComesBackAtOnceComesWithAllItHas()
    {
        Program server = Make();
        Program client = Make();
        Connect(server, client);
        client.Replication.SetFocus(Double3.Zero);
        Program[] all = With(server, client);
        Run(30, all);
        try
        {
            Assert.True(server.Net.Simulate(100));
            Entity crate = server.Spawn(new Double3(49, 0, 0), "Crate");
            server.World.Set(crate, new Replicated { Relevance = 50 });
            uint id = server.NetIdOf(crate);
            int moves = 0;
            Pump(() => client.World.TryGet(client.Find(id), out Health h) && h.Current == 10, all, extra: () => server.World.Set(crate, Transform.At(new Double3(49, ++moves * 0.001, 0))));
            Run(20, all, extra: () => server.World.Set(crate, Transform.At(new Double3(49, ++moves * 0.001, 0))));
            Entity first = client.Find(id);

            // Out of reach for one tick, while confirmations of its old packets are on their way.
            server.World.Set(crate, Transform.At(new Double3(57, 0, 0)));
            Run(1, [server], 1f / 30);
            server.World.Set(crate, Transform.At(new Double3(49, 0, 0)));
            Pump(() => !client.Find(id).IsNull && client.Find(id) != first, all);
            Pump(() => client.World.TryGet(client.Find(id), out Health h) && h.Current == 10, all, seconds: 4);
        }
        finally
        {
            _ = server.Net.Simulate(0);
        }
    }

    [Fact]
    public void ABandwidthAboveWhatTheTransportSendsStillComesToRest()
    {
        Program server = Make(bandwidth: 8 * 1024 * 1024);
        Program client = Make();
        for (int i = 0; i < 3000; i++)
        {
            _ = server.Spawn(new Double3(i, 0, 0));
        }

        Connect(server, client);
        Program[] all = With(server, client);
        ReplicationPeer peer = server.Replication.Connections[0];
        int quiet = 0;
        Pump(
            () =>
            {
                quiet = peer.EntityCount == 3000 && client.World.TryGet(client.Find(3000), out Health _) && peer.SnapshotBytes < 100 ? quiet + 1 : 0;
                return quiet > 30; // half a second in which every packet was empty: the client confirmed all it was sent
            },
            all,
            seconds: 30);
    }

    [Fact]
    public void AWorldAtRestCostsTheServerNoGarbage()
    {
        Program server = Make();
        Assert.NotEqual(0, server.Replication.Host());
        for (int i = 0; i < 500; i++)
        {
            _ = server.Spawn(new Double3(i, 0, 0));
        }

        void Tick()
        {
            server.Replication.Receive(1f / 30);
            server.Replication.Send();
        }

        for (int i = 0; i < 5; i++)
        {
            Tick();
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10; i++)
        {
            Tick();
        }

        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 10 * 1024);
    }

    [Fact]
    public void ThreeProgramsShareOneServerThatHasNoFocusForAnyone()
    {
        Program server = Make();
        Program one = Make();
        Program two = Make();
        Connect(server, one, two);
        Entity far = server.Spawn(new Double3(5000, 0, 0));
        server.World.Set(far, new Replicated { Relevance = 10 }); // nobody owns anything, so nobody is far from it
        uint id = server.NetIdOf(far);
        Pump(() => !one.Find(id).IsNull && !two.Find(id).IsNull, With(server, one, two));
    }

    // ---- Relevance and hierarchies

    // A client that looks at the origin, a car that is out of its reach (or not) and a turret on it that says nothing of its own.
    private (Program Server, Program Client, Program[] All, Entity Car, Entity Turret) CarAndTurret(double at, float turretRelevance = 0)
    {
        Program server = Make();
        Program client = Make();
        Connect(server, client);
        client.Replication.SetFocus(Double3.Zero);
        Program[] all = With(server, client);
        Run(30, all);
        Entity car = server.Spawn(new Double3(at, 0, 0), "Car");
        server.World.Set(car, new Replicated { Relevance = 50 });
        Entity turret = server.Spawn(new Double3(0, 1, 0), "Turret", parent: car);
        server.World.Set(turret, new Replicated { Relevance = turretRelevance });
        return (server, client, all, car, turret);
    }

    [Fact]
    public void WhatIsOnAnEntityThatIsOutOfReachIsOutOfReachWithIt()
    {
        (Program server, Program client, Program[] all, Entity car, Entity turret) = CarAndTurret(80);
        uint carId = server.NetIdOf(car);
        uint turretId = server.NetIdOf(turret);
        Run(60, all);
        Assert.True(client.Find(carId).IsNull);
        Assert.True(client.Find(turretId).IsNull);

        for (int round = 0; round < 2; round++)
        {
            server.World.Set(car, Transform.At(new Double3(40, 0, 0)));
            Pump(() => !client.Find(turretId).IsNull && client.World.TryGet(client.Find(turretId), out Health _), all);
            Assert.Equal(client.Find(carId), client.World.GetParent(client.Find(turretId)));
            server.World.Set(turret, new Health { Current = 60 + round });
            Pump(() => client.World.Get<Health>(client.Find(turretId)).Current == 60 + round, all);

            server.World.Set(car, Transform.At(new Double3(80, 0, 0)));
            Pump(() => client.Find(carId).IsNull && client.Find(turretId).IsNull, all);
            Assert.Empty(client.World.UserEntities());
        }
    }

    [Fact]
    public void ADetailMayBeOutOfReachWhileWhatItIsOnIsNot()
    {
        (Program server, Program client, Program[] all, Entity car, Entity turret) = CarAndTurret(40, turretRelevance: 20);
        uint carId = server.NetIdOf(car);
        uint turretId = server.NetIdOf(turret);
        Pump(() => !client.Find(carId).IsNull, all);
        Run(30, all);
        Assert.True(client.Find(turretId).IsNull);

        server.World.Set(car, Transform.At(new Double3(10, 0, 0)));
        Pump(() => !client.Find(turretId).IsNull, all);
        Assert.Equal(client.Find(carId), client.World.GetParent(client.Find(turretId)));
    }

    [Fact]
    public void WhatAClientOwnsBringsWhatItIsOn()
    {
        (Program server, Program client, Program[] all, Entity car, Entity turret) = CarAndTurret(80);
        server.Replication.SetOwner(turret, client.Replication.LocalNumber);
        // The client owns something now, which is what its reach is measured from: another thing it owns stays at the origin.
        Entity body = server.World.CreateEntity("Body");
        server.World.Set(body, Transform.At(Double3.Zero));
        server.World.Set(body, new Replicated { Owner = client.Replication.LocalNumber });

        Pump(() => !client.Find(server.NetIdOf(turret)).IsNull, all);
        Assert.Equal(client.Find(server.NetIdOf(car)), client.World.GetParent(client.Find(server.NetIdOf(turret))));
        Assert.False(client.Find(server.NetIdOf(car)).IsNull);
    }

    [Fact]
    public void AnEntityTakenOffAnotherThatIsDestroyedRightAfterStays()
    {
        (Program server, Program client, Program[] all, Entity car, Entity turret) = CarAndTurret(40);
        uint turretId = server.NetIdOf(turret);
        Pump(() => !client.Find(turretId).IsNull && client.World.TryGet(client.Find(turretId), out Health _), all);

        server.World.Reparent(turret, null, keepWorldTransform: true);
        server.World.Destroy(car);
        Pump(() => client.World.UserEntities().Count == 1, all);
        server.World.Set(turret, new Health { Current = 33 });
        Pump(() => client.World.IsAlive(client.Find(turretId)) && client.World.Get<Health>(client.Find(turretId)).Current == 33, all);

        Assert.True(client.World.GetParent(client.Find(turretId)).IsNull);
        Assert.Equal(40, client.World.Get<Transform>(client.Find(turretId)).Position.X, 1e-3);
    }

    [Fact]
    public void AReferenceToAnEntityOutOfReachIsThereWhenTheEntityIs()
    {
        (Program server, Program client, Program[] all, Entity car, _) = CarAndTurret(80);
        Entity radar = server.Spawn(Double3.Zero, "Radar");
        server.World.Set(radar, new Everything { Target = car, Int32 = 2 });
        uint carId = server.NetIdOf(car);
        uint radarId = server.NetIdOf(radar);
        Pump(() => !client.Find(radarId).IsNull && client.World.TryGet(client.Find(radarId), out Everything _), all);
        Assert.True(client.World.Get<Everything>(client.Find(radarId)).Target.IsNull);

        for (int round = 0; round < 2; round++)
        {
            server.World.Set(car, Transform.At(new Double3(40, 0, 0)));
            Pump(() => !client.Find(carId).IsNull, all);
            Run(30, all);
            Assert.Equal(client.Find(carId), client.World.Get<Everything>(client.Find(radarId)).Target);
            Assert.Equal(2, client.World.Get<Everything>(client.Find(radarId)).Int32);
            server.World.Set(car, Transform.At(new Double3(80, 0, 0)));
            Pump(() => client.Find(carId).IsNull, all);
        }
    }

    [Fact]
    public void WhatASpawnedHandlerMakesHasItsNameOnTheClient()
    {
        Program server = Make();
        Program client = Make();
        Connect(server, client);
        Entity crate = default;
        server.Replication.Spawned.Connect(entity =>
        {
            if (crate.IsNull)
            {
                crate = server.Spawn(new Double3(1, 0, 0), "Crate");
            }
        });
        _ = server.Spawn(Double3.Zero, "Box");
        Pump(() => !crate.IsNull && !client.Find(server.NetIdOf(crate)).IsNull, With(server, client));

        Assert.Equal("Crate", client.World.GetName(client.Find(server.NetIdOf(crate))));
    }
}
