using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Network.Replication;
using Weft.Reflection;
using Xunit;
using static Weft.Network.Tests.Replication.ReplicationKit;

namespace Weft.Network.Tests.Replication;

/// <summary>Prediction of owned entities: inputs, the step on both sides, reconciliation and what is shown.</summary>
public sealed class PredictionTests : IDisposable
{
    private const float Speed = 6f;
    private const int Pace = 16;
    private readonly List<Program> _programs = [];

    // An entity with a Counter is stepped: it moves by the input, and counts the ticks that moved it.
    private sealed class Mover(World world) : INetSimulation
    {
        public float MaxX { get; set; } = float.PositiveInfinity;

        public int Replays { get; private set; }

        public ReplicationSystem? Replication { get; set; }

        public bool Simulates(Entity entity) => world.Has<Counter>(entity);

        public Action? Stepped { get; set; }

        public void Simulate(Entity entity, ScriptRecord input, float dt)
        {
            Replays += Replication!.IsReplaying ? 1 : 0;
            Stepped?.Invoke();
            Vector3 move = default;
            foreach ((string name, Value value) in input.Fields)
            {
                if (name == "move")
                {
                    move = value.ToVector3();
                }
            }

            if (move == default)
            {
                return;
            }

            Transform transform = world.Get<Transform>(entity);
            transform.Position += new Double3(move.X, move.Y, move.Z) * (Speed * dt);
            transform.Position = new Double3(Math.Min(transform.Position.X, MaxX), transform.Position.Y, transform.Position.Z);
            world.Set(entity, in transform);
            world.Set(entity, new Counter { Value = world.Get<Counter>(entity).Value + 1 });
        }
    }

    private sealed class Player
    {
        public required Program Program { get; init; }

        public required Mover Mover { get; init; }

        public Vector3 Move { get; set; }

        public int Moves { get; private set; }

        public ScriptRecord Sample()
        {
            Moves += Move == default ? 0 : 1;
            return new ScriptRecord().With("move", Value.Vector(Move));
        }
    }

    private Player Make()
    {
        var program = new Program();
        _programs.Add(program);
        var mover = new Mover(program.World) { Replication = program.Replication };
        program.Replication.Simulation = mover;
        var player = new Player { Program = program, Mover = mover };
        program.Replication.InputProvider = player.Sample;
        return player;
    }

    public void Dispose()
    {
        foreach (Program program in _programs)
        {
            Assert.True(program.Net.Simulate(0, 0));
            program.Dispose();
        }
    }

    private static Entity Owned(Player server, int owner, string name, Double3 at)
    {
        Entity entity = server.Program.Spawn(at, name, health: 1);
        server.Program.World.Set(entity, new Counter());
        server.Program.Replication.SetOwner(entity, owner);
        return entity;
    }

    private static double X(Program program, Entity entity) => program.Replication.SteppedTransformOf(entity)!.Value.Position.X;

    // The client has its entity, and predicts it.
    private static Entity Arrive(Player server, Player client, Entity entity, Program[] all)
    {
        uint id = server.Program.NetIdOf(entity);
        Pump(() => !client.Program.Find(id).IsNull && client.Program.Replication.SteppedTransformOf(client.Program.Find(id)) is not null, all, paceMilliseconds: Pace);
        return client.Program.Find(id);
    }

    private static void Settle(Player server, Player client, Entity mine, Entity copy, Program[] all) =>
        Pump(
            () => client.Program.World.Get<Counter>(copy).Value == server.Program.World.Get<Counter>(mine).Value
                && server.Program.World.Get<Counter>(mine).Value == client.Moves
                && Math.Abs(X(client.Program, copy) - X(server.Program, mine)) < 1e-4
                && client.Program.Replication.CorrectionOffsetOf(copy) == 0,
            all, paceMilliseconds: Pace, seconds: 30);

    [Fact]
    public void AnOwnedEntityMovesAtOnceAndAgreesWithTheServerWithLagAndLoss()
    {
        Player server = Make();
        Player client = Make();
        Connect(server.Program, client.Program);
        Program[] all = With(server.Program, client.Program);
        Entity mine = Owned(server, 1, "Mine", default);
        Entity copy = Arrive(server, client, mine, all);
        Assert.True(server.Program.Net.Simulate(100, 0.1f));

        client.Move = Vector3.UnitX;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Run(6, all, paceMilliseconds: Pace);
        double waited = clock.Elapsed.TotalMilliseconds;
        Assert.True(X(client.Program, copy) > 0.2, "the client moves before the server can have heard of it");
        if (waited < 100)
        {
            Assert.Equal(0, server.Program.World.Get<Transform>(mine).Position.X); // the first input is still on its way
        }
        else
        {
            Assert.True(X(server.Program, mine) < X(client.Program, copy), $"the server is behind the client ({waited:F0} ms went by: a slow machine)");
        }

        float worst = 0;
        for (int i = 0; i < 90; i++)
        {
            Run(1, all, paceMilliseconds: Pace);
            worst = Math.Max(worst, client.Program.Replication.LastCorrectionOf(copy));
        }

        client.Move = default;
        Settle(server, client, mine, copy, all);
        Assert.True(client.Mover.Replays > 0);
        Assert.True(worst < 1e-3f, $"the same step on both sides needs no correction, and was corrected by {worst} m");

        // Every input was applied once, though one packet in ten was lost: the server moved as many ticks as the client did.
        Assert.Equal(client.Moves, server.Program.World.Get<Counter>(mine).Value);
        Assert.InRange(X(server.Program, mine) - (client.Moves * Speed / 30), -1e-4, 1e-4);
    }

    [Fact]
    public void TicksThatNeverArriveRepeatTheLastInput()
    {
        Player server = Make();
        Player client = Make();
        Connect(server.Program, client.Program);
        Program[] all = With(server.Program, client.Program);
        Entity mine = Owned(server, 1, "Mine", default);
        Entity copy = Arrive(server, client, mine, all);

        client.Move = Vector3.UnitX;
        Run(30, all, paceMilliseconds: Pace);
        Assert.True(server.Program.Net.Simulate(0, 1f)); // nothing gets through, for longer than the inputs are repeated
        Run(30, all, paceMilliseconds: Pace);
        Assert.True(server.Program.Net.Simulate(0, 0));
        Run(30, all, paceMilliseconds: Pace);
        client.Move = default;

        Assert.True(server.Program.Replication.MissedInputsOf(1) > 0);
        Settle(server, client, mine, copy, all); // what was repeated is what the client did: they still agree
    }

    [Fact]
    public void TheServersCorrectionIsReplayedOverAndASmallOneFadesWhileALargeOneSnaps()
    {
        Player server = Make();
        Player client = Make();
        server.Mover.MaxX = 1; // a rule the client does not know
        Connect(server.Program, client.Program);
        Program[] all = With(server.Program, client.Program);
        Entity mine = Owned(server, 1, "Mine", default);
        Entity copy = Arrive(server, client, mine, all);

        client.Move = Vector3.UnitX;
        Run(40, all, paceMilliseconds: Pace);
        client.Move = default;
        Pump(() => Math.Abs(X(client.Program, copy) - 1) < 1e-4 && client.Program.Replication.CorrectionOffsetOf(copy) == 0, all, paceMilliseconds: Pace);
        Assert.Equal(1, server.Program.World.Get<Transform>(mine).Position.X);

        // Half a metre: shown over a few frames.
        server.Program.World.Set(mine, Transform.At(new Double3(1, 0, 0.5)));
        Pump(() => client.Program.Replication.CorrectionOffsetOf(copy) > 0, all, paceMilliseconds: Pace);
        Assert.InRange(client.Program.Replication.CorrectionOffsetOf(copy), 0.1, 0.5);
        Assert.True(client.Program.World.Get<Transform>(copy).Position.Z < 0.45);
        Pump(() => client.Program.Replication.CorrectionOffsetOf(copy) == 0, all, paceMilliseconds: Pace);
        Assert.InRange(client.Program.World.Get<Transform>(copy).Position.Z, 0.499, 0.501);

        // Twenty metres: at once.
        server.Program.World.Set(mine, Transform.At(new Double3(1, 0, 20)));
        Pump(() => client.Program.World.Get<Transform>(copy).Position.Z > 1, all, paceMilliseconds: Pace);
        Assert.InRange(client.Program.World.Get<Transform>(copy).Position.Z, 19.999, 20.001);
        Assert.Equal(0, client.Program.Replication.CorrectionOffsetOf(copy));
    }

    [Fact]
    public void AClientMovesOnlyWhatItOwns()
    {
        Player server = Make();
        Player first = Make();
        Player second = Make();
        Connect(server.Program, first.Program, second.Program);
        Program[] all = With(server.Program, first.Program, second.Program);
        Entity a = Owned(server, first.Program.Replication.LocalNumber, "A", default);
        Entity b = Owned(server, second.Program.Replication.LocalNumber, "B", default);
        Entity copyOfB = Arrive(server, second, b, all);
        _ = Arrive(server, first, a, all);

        second.Move = Vector3.UnitX;
        Run(40, all, paceMilliseconds: Pace);
        second.Move = default;
        Settle(server, second, b, copyOfB, all);
        Assert.True(server.Program.World.Get<Transform>(b).Position.X > 1);
        Assert.Equal(0, server.Program.World.Get<Transform>(a).Position.X);
        Assert.Equal(0, server.Program.World.Get<Counter>(a).Value);
    }

    [Fact]
    public void AClientThatRunsFastGetsNoMoreTicksThanTimeGave()
    {
        Player server = Make();
        Player client = Make();
        Connect(server.Program, client.Program);
        Program[] all = With(server.Program, client.Program);
        Entity mine = Owned(server, 1, "Mine", default);
        _ = Arrive(server, client, mine, all);

        client.Move = Vector3.UnitX;
        long start = server.Program.Replication.Tick;
        for (int i = 0; i < 90; i++)
        {
            server.Program.Step(1f / 60);
            client.Program.Step(0.1f); // six times as fast
            System.Threading.Thread.Sleep(2);
        }

        Assert.True(client.Moves > 100);
        Assert.InRange(server.Program.World.Get<Counter>(mine).Value, 1, server.Program.Replication.Tick - start + 6);
    }

    [Fact]
    public void TheServersOwnEntitiesTakeTheServersInputAndAnInputThatCannotBeSentIsEmpty()
    {
        Player server = Make();
        Entity mine = server.Program.Spawn(default, "Host", health: 1);
        server.Program.World.Set(mine, new Counter());
        Assert.True(server.Program.Replication.Host(0) > 0);
        server.Move = Vector3.UnitX;
        Run(20, [server.Program], paceMilliseconds: 0);
        Assert.InRange(server.Program.World.Get<Counter>(mine).Value, 9, 10);

        server.Program.Replication.InputProvider = () => new ScriptRecord().With("move", Value.Vector(Vector3.UnitX)).With("chat", Value.String(new string('a', 33)));
        int before = server.Program.World.Get<Counter>(mine).Value;
        Run(20, [server.Program], paceMilliseconds: 0);
        Assert.Equal(before, server.Program.World.Get<Counter>(mine).Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AStepMayLeaveTheSession(bool onServer)
    {
        Player server = Make();
        Player client = Make();
        Player other = Make();
        Connect(server.Program, client.Program, other.Program);
        Program[] all = With(server.Program, client.Program, other.Program);
        int number = client.Program.Replication.LocalNumber;
        Entity a = Owned(server, number, "A", default);
        Entity b = Owned(server, number, "B", new Double3(5, 0, 0));
        _ = Arrive(server, client, a, all);
        _ = Arrive(server, client, b, all);
        client.Move = Vector3.UnitX;

        Player leaving = onServer ? server : client;
        int at = 0;
        leaving.Mover.Stepped = () =>
        {
            // Anywhere: in a tick of prediction, in a replay, in the server's tick.
            if (++at == 5)
            {
                leaving.Program.Replication.Leave();
            }
        };
        Run(60, all, paceMilliseconds: Pace);

        Assert.True(at >= 5);
        Assert.False(leaving.Program.Replication.IsServer || leaving.Program.Replication.IsClient);
    }

    [Fact]
    public void AStepOfAReplayMayLeaveTheSession()
    {
        Player server = Make();
        Player client = Make();
        Connect(server.Program, client.Program);
        Program[] all = With(server.Program, client.Program);
        int number = client.Program.Replication.LocalNumber;
        Entity a = Owned(server, number, "A", default);
        Entity b = Owned(server, number, "B", new Double3(5, 0, 0));
        _ = Arrive(server, client, a, all);
        _ = Arrive(server, client, b, all);
        client.Move = Vector3.UnitX;
        client.Mover.Stepped = () =>
        {
            if (client.Program.Replication.IsReplaying)
            {
                client.Program.Replication.Leave();
            }
        };

        Pump(() => !client.Program.Replication.IsClient, all, paceMilliseconds: Pace);
    }
}
