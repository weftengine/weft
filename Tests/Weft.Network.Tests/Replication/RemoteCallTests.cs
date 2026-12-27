using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Network.Replication;
using Weft.Reflection;
using Xunit;
using static Weft.Network.Tests.Replication.ReplicationKit;

namespace Weft.Network.Tests.Replication;

/// <summary>Remote calls: each direction, their order with spawns, what they can carry and how much, who may call what, and what happens to the unreliable ones on a bad network.</summary>
public sealed class RemoteCallTests : IDisposable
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

    [Fact]
    public void CallsGoFromAClientToTheServerAndFromTheServerToOneAllAllButOneAndTheOwner()
    {
        Program server = Make();
        Program one = Make();
        Program two = Make();
        Connect(server, one, two);
        Program[] all = With(server, one, two);

        var onServer = new List<(int Caller, string Text)>();
        server.Replication.On("say", (caller, arguments) => onServer.Add((caller!.Number, arguments[0].ToStringValue())), fromClients: true);
        var heard = new Dictionary<Program, List<string>> { [one] = [], [two] = [] };
        foreach (Program client in new[] { one, two })
        {
            client.Replication.On("hear", (caller, arguments) =>
            {
                Assert.Null(caller);
                heard[client].Add(arguments[0].ToStringValue());
            });
        }

        one.Replication.CallServer("say", [Value.String("from one")]);
        two.Replication.CallServer("say", [Value.String("from two")]);
        Pump(() => onServer.Count == 2, all);
        (int, string)[] expected = [(one.Replication.LocalNumber, "from one"), (two.Replication.LocalNumber, "from two")]; // the clients' numbers are in the order they joined, which is either
        Assert.Equal(expected.Order().ToArray(), onServer.Order().ToArray());

        ReplicationPeer first = server.Replication.Connections.Single(peer => peer.Number == one.Replication.LocalNumber);
        Entity owned = server.Spawn(Double3.Zero, "Owned");
        server.Replication.SetOwner(owned, two.Replication.LocalNumber);
        server.Replication.CallClient(first, "hear", [Value.String("only one")]);
        server.Replication.CallAll("hear", [Value.String("everyone")]);
        server.Replication.CallAll("hear", [Value.String("not one")], except: first);
        server.Replication.CallOwner(owned, "hear", [Value.String("the owner")]);
        Pump(() => heard[one].Count >= 2 && heard[two].Count >= 3, all);
        Run(10, all);
        Assert.Equal(["only one", "everyone"], heard[one]);
        Assert.Equal(["everyone", "not one", "the owner"], heard[two]);
    }

    [Fact]
    public void ACallThatNamesAnEntityOfTheSameFrameArrivesAfterItsSpawn()
    {
        Program server = Make();
        Program client = Make();
        Connect(server, client);

        var found = new List<bool>();
        client.Replication.On("look", (_, arguments) =>
        {
            Entity byValue = arguments[0].ToEntity();
            Entity byNumber = client.Replication.EntityOfNetId(arguments[1].ToUInt32()) ?? default;
            found.Add(client.World.IsAlive(byValue) && byValue == byNumber);
        });

        for (int i = 0; i < 20; i++)
        {
            Entity crate = server.Spawn(new Double3(i, 0, 0), $"Crate{i}");
            server.Replication.CallAll("look", [Value.Entity(crate), Value.Int(server.Replication.NetIdOf(crate))]);
        }

        Pump(() => found.Count == 20, With(server, client));
        Assert.All(found, Assert.True);
    }

    [Fact]
    public void EveryKindOfValueRoundTripsAndAnEntityThatIsNotThereIsNil()
    {
        Program server = Make();
        Program client = Make();
        Connect(server, client);
        IReadOnlyList<Value>? got = null;
        client.Replication.On("values", (_, arguments) => got = arguments);

        var table = new ScriptRecord().With("name", Value.String("door")).With("list", Value.List([Value.Int(1), Value.List([]), Value.Table(new ScriptRecord().With("x", Value.Bool(true)))]));
        Entity unreplicated = server.World.CreateEntity("Local");
        server.Replication.CallAll("values",
        [
            default, Value.Bool(true), Value.Bool(false), Value.Float(1.5), Value.Int(long.MinValue), Value.Int(-3), Value.String("héllo"), Value.Vector(new Vector3(1, 2, 3)),
            Value.Quat(new Quaternion(0.1f, 0.2f, 0.3f, 0.9f)), Value.Buffer([0, 1, 255]), Value.Table(table), Value.Entity(unreplicated),
        ]);
        Pump(() => got is not null, With(server, client));

        Assert.Equal(12, got!.Count);
        Assert.True(got[0].IsNil);
        Assert.True(got[1].ToBool());
        Assert.False(got[2].ToBool());
        Assert.Equal(1.5, got[3].ToDouble());
        Assert.Equal(long.MinValue, got[4].ToInt64());
        Assert.Equal(-3, got[5].ToInt64());
        Assert.Equal("héllo", got[6].ToStringValue());
        Assert.Equal(new Vector3(1, 2, 3), got[7].ToVector3());
        Assert.Equal(new Quaternion(0.1f, 0.2f, 0.3f, 0.9f), got[8].ToQuaternion());
        Assert.Equal([0, 1, 255], got[9].ToBuffer());
        var record = (ScriptRecord)got[10].ToTable();
        Dictionary<string, Value> fields = record.Fields.ToDictionary();
        Assert.Equal("door", fields["name"].ToStringValue());
        IReadOnlyList<Value> list = fields["list"].ToList();
        Assert.Equal(1, list[0].ToInt64());
        Assert.Empty(list[1].ToList());
        Assert.True(((ScriptRecord)list[2].ToTable()).Fields.Single().Value.ToBool());
        Assert.True(got[11].IsNil);
    }

    [Fact]
    public void ACallThatIsTooDeepOrTooLargeOrCannotBeSentIsAnErrorWhereItIsMade()
    {
        Program server = Make();
        Program client = Make();
        Assert.Throws<ValueException>(() => server.Replication.CallAll("x", []));
        Assert.Throws<ValueException>(() => client.Replication.CallServer("x", []));
        Connect(server, client);
        Assert.Throws<ValueException>(() => client.Replication.CallAll("x", []));
        Assert.Throws<ValueException>(() => server.Replication.CallServer("x", []));

        Value deep = Value.List([]);
        for (int i = 1; i < 8; i++)
        {
            deep = Value.List([deep]);
        }

        server.Replication.CallAll("x", [deep]); // eight levels are fine
        ValueException tooDeep = Assert.Throws<ValueException>(() => server.Replication.CallAll("x", [Value.List([deep])]));
        Assert.Contains("8", tooDeep.Message, StringComparison.Ordinal);

        server.Replication.CallAll("x", [Value.Buffer(new byte[60_000])]);
        ValueException tooLarge = Assert.Throws<ValueException>(() => server.Replication.CallAll("x", [Value.Buffer(new byte[40_000]), Value.String(new string('a', 40_000))]));
        Assert.Contains("65536", tooLarge.Message, StringComparison.Ordinal);
        Assert.Throws<ValueException>(() => server.Replication.CallAll("x", [Value.Object(server.Replication)]));
        Assert.Throws<ValueException>(() => server.Replication.CallAll("", []));
        Assert.Throws<ValueException>(() => server.Replication.CallAll(new string('n', 200), []));
    }

    [Fact]
    public void ReliableCallsThatTheConnectionDoesNotTakeAtOnceArriveLaterAndInOrder()
    {
        Program server = Make();
        Program client = Make();
        Connect(server, client);
        var arrived = new List<int>();
        client.Replication.On("big", (_, arguments) => arrived.Add(arguments[0].ToInt32()));
        string text = new('x', 60_000);
        for (int i = 0; i < 12; i++)
        {
            server.Replication.CallAll("big", [Value.Int(i), Value.String(text)]);
        }

        Pump(() => arrived.Count == 12, With(server, client), seconds: 20);
        Assert.Equal(Enumerable.Range(0, 12), arrived);
    }

    [Fact]
    public void ACallToTheServerThatTheConnectionDoesNotTakeIsAnError()
    {
        Program server = Make();
        Program client = Make();
        Connect(server, client);
        string text = new('x', 60_000);
        ValueException problem = Assert.Throws<ValueException>(() =>
        {
            for (int i = 0; i < 12; i++)
            {
                client.Replication.CallServer("big", [Value.String(text)]);
            }
        });
        Assert.Contains("waiting to be sent", problem.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheCountOfAListIsNotBelievedBeforeItsItemsAreThere()
    {
        // Eight lists in each other that all say they have tens of thousands of items, and then nothing.
        var writer = new WireWriter();
        for (int i = 0; i < Protocol.MaxCallDepth; i++)
        {
            writer.WriteByte(CallCodec.TagList);
            writer.WriteVarUInt(60_000);
        }

        writer.WriteBytes(new byte[] { 255 });
        byte[] message = new byte[Protocol.MaxCallBytes];
        writer.Span.CopyTo(message);

        long before = GC.GetAllocatedBytesForCurrentThread();
        _ = Assert.Throws<WireFormatException>(() =>
        {
            var reader = new WireReader(message);
            _ = CallCodec.Read(ref reader, null!);
        });
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 256 * 1024);
    }

    [Fact]
    public void AClientCallingWhatIsNotOpenToClientsIsDroppedAndWarnedOnceForTheName()
    {
        Program server = Make();
        Program client = Make();
        Connect(server, client);
        int ran = 0;
        int open = 0;
        server.Replication.On("closed", (_, _) => ran++);
        server.Replication.On("open", (_, _) => open++, fromClients: true);
        server.Replication.On("fails", (_, _) => throw new ValueException("boom"), fromClients: true);

        for (int i = 0; i < 5; i++)
        {
            client.Replication.CallServer("closed", []);
            client.Replication.CallServer("nothing", [Value.Int(i)]);
        }

        client.Replication.CallServer("fails", []); // a handler that fails is logged and nothing else
        client.Replication.CallServer("open", []);
        Pump(() => open == 1, With(server, client));
        Assert.Equal(0, ran);
        Assert.Equal((10, 2), server.Replication.DroppedCalls);
        Assert.Single(server.Replication.Connections);
    }
}
