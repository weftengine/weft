using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Core.Assets;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Native.Tests;
using Weft.Network.Replication;
using Weft.Reflection;
using Xunit;

namespace Weft.Network.Tests.Replication;

/// <summary>One program of a replication test: a world, a network system and the replication between them, stepped by hand with the time each step is told.</summary>
internal sealed class Program : IDisposable
{
    public Program(string gameVersion = "", int tickRate = 30, float delay = 0.1f, int bandwidth = ReplicationSystem.DefaultBandwidth, VirtualFileSystem? files = null, AssetDatabase? assets = null, int maxClients = ReplicationSystem.DefaultMaxClients)
    {
        NativeRequirements.Require(typeof(Weft.Native.Net.Net).Assembly, "weft_net");
        NativeRequirements.Require(typeof(Weft.Native.Flecs.Ecs).Assembly, "flecs");
        World = new World { Files = files, Assets = assets };
        World.RegisterAssetType("thing", handle => handle == 0 ? null : new AssetRef($"res://things/{handle}.bin", new AssetUid(1000 + handle)), reference => (uint)(reference.Uid.Value - 1000));
        World.RegisterAssetType("name", handle => handle == 0 ? null : new AssetRef($"#Hand|{handle}", AssetUid.None), reference => reference.HasPath ? uint.Parse(reference.Path.AsSpan("#Hand|".Length), System.Globalization.CultureInfo.InvariantCulture) : 0);
        World.RegisterAssetType("part", handle => handle == 0 ? null : new AssetRef($"res://walk.glb#Clip|{handle}", new AssetUid(7)), reference => reference.HasPath ? uint.Parse(reference.Path.AsSpan(reference.Path.LastIndexOf('|') + 1), CultureInfo.InvariantCulture) : 0);
        Net = new NetSystem();
        Replication = new ReplicationSystem(World, Net, new ReplicationOptions { GameVersion = gameVersion, TickRate = tickRate, InterpolationDelay = delay, Bandwidth = bandwidth, MaxClients = maxClients });
    }

    public World World { get; }

    public NetSystem Net { get; }

    public ReplicationSystem Replication { get; }

    /// <summary>One frame the way a session runs it: the network, what arrived, the world, then the server's snapshots.</summary>
    public void Step(float dt)
    {
        Net.Update();
        Replication.Receive(dt);
        World.Progress(dt);
        Replication.Send();
    }

    public void Dispose()
    {
        Replication.Dispose();
        Net.Dispose();
        World.Dispose();
    }

    /// <summary>Makes an entity the server shows to its clients.</summary>
    public Entity Spawn(Double3 position, string? name = null, int health = 10, Entity? parent = null)
    {
        Entity entity = World.CreateEntity(name, parent);
        World.Set(entity, Transform.At(position));
        World.Set(entity, new Health { Current = health, Max = 100 });
        World.Set(entity, new Replicated());
        return entity;
    }

    public uint NetIdOf(Entity entity) => World.Get<Replicated>(entity).NetId;

    /// <summary>What the program is doing, for a test that timed out: its part, its port and its connections.</summary>
    public string Describe()
    {
        string part = Replication.IsServer ? "server" : Replication.IsClient ? "client " + Replication.LocalNumber : "off";
        string peers = string.Join(", ", Replication.Connections.Select(peer => $"#{peer.Number} {peer.Address} ping {peer.Ping} ms, {peer.EntityCount} entities"));
        return $"{part} (port {Net.ListeningPort}, {Net.Status}) with [{peers}]";
    }

    /// <summary>The entity of this program that the net id names, once it has arrived.</summary>
    public Entity Find(uint netId) => Replication.ClientEntityOf(netId);
}

/// <summary>A client that speaks the wire format by hand, to send what a real client never does.</summary>
internal sealed class RawClient : IDisposable
{
    public RawClient(Program server, params Program[] others)
    {
        bool up = false;
        Net.Connected.Connect(_ => up = true);
        Net.Disconnected.Connect((_, reason, _) => Ended = reason);
        Net.BytesReceived += (connection, bytes, lane) =>
        {
            if (bytes[0] == Protocol.MessageGoodbye && lane == Protocol.LaneControl)
            {
                var reader = new WireReader(bytes.AsSpan(1));
                Ended = reader.ReadString();
            }
            else if (bytes[0] == Protocol.MessageOwnerAck && lane == Protocol.LaneSnapshot)
            {
                var reader = new WireReader(bytes.AsSpan(1));
                OwnerAck = (reader.ReadUInt32(), reader.ReadUInt32());
            }
            else if (bytes[0] == Protocol.MessageComponents && lane == Protocol.LaneControl)
            {
                var reader = new WireReader(bytes.AsSpan(1));
                int first = (int)reader.ReadVarUInt();
                int count = reader.ReadCount();
                for (int i = 0; i < count; i++)
                {
                    WireIds[reader.ReadString()] = first + i;
                    _ = reader.ReadUInt32();
                    _ = reader.ReadByte();
                }
            }
        };
        Connection = Net.Connect($"127.0.0.1:{server.Net.ListeningPort}")!;
        Assert.True(Connection.ConfigureLanes(Protocol.LaneCount));
        ReplicationKit.Pump(() => up, [server, .. others], extra: Net.Update);
    }

    public NetSystem Net { get; } = new();

    public NetConnection Connection { get; }

    /// <summary>What the server said when it ended the connection, or null.</summary>
    public string? Ended { get; private set; }

    public (uint Newest, uint Bits) OwnerAck { get; private set; }

    public Dictionary<string, int> WireIds { get; } = [];

    /// <summary>Joins the session.</summary>
    public void Hello(Program server)
    {
        Send(Protocol.LaneControl, reliable: true, writer =>
        {
            writer.WriteByte(Protocol.MessageHello);
            writer.WriteUInt32(Protocol.Magic);
            writer.WriteUInt16(Protocol.Version);
            writer.WriteString("");
            writer.WriteString("");
        });
        int before = server.Replication.Connections.Count;
        ReplicationKit.Pump(() => server.Replication.Connections.Count > before, [server], extra: Net.Update);
    }

    public bool Send(int lane, bool reliable, Action<WireWriter> write)
    {
        var writer = new WireWriter();
        write(writer);
        return Connection.SendBytes(writer.Span, reliable, lane);
    }

    /// <summary>Sends an owner's change of one component.</summary>
    public void SendOwned<T>(uint sequence, uint netId, T value)
        where T : unmanaged
    {
        ComponentInfo info = TypeRegistry.FindComponent(typeof(T).Name)!;
        var data = new WireWriter();
        unsafe
        {
            ComponentCodec.Encode(info, (byte*)&value, data, null!);
        }

        Assert.True(Send(Protocol.LaneOwner, reliable: false, writer =>
        {
            writer.WriteByte(Protocol.MessageOwnerState);
            writer.WriteUInt32(sequence);
            writer.WriteVarUInt(1);
            writer.WriteVarUInt(netId);
            writer.WriteVarUInt(1);
            writer.WriteVarUInt((uint)WireIds[info.Name]);
            writer.WriteVarUInt((uint)data.Length);
            writer.WriteBytes(data.Span);
        }));
    }

    public void Dispose() => Net.Dispose();
}

internal static class ReplicationKit
{
    /// <summary>Steps every program (the first is the server) until the condition holds, or fails after the time that is given (real time: the transport has its own clock).</summary>
    public static void Pump(Func<bool> done, Program[] programs, float dt = 1f / 60f, double seconds = 10, Action? extra = null, int paceMilliseconds = 1)
    {
        var clock = Stopwatch.StartNew();
        while (!done())
        {
            Assert.True(clock.Elapsed.TotalSeconds < seconds, "timed out waiting: " + string.Join("; ", programs.Select(p => p.Describe())));
            foreach (Program program in programs)
            {
                program.Step(dt);
            }

            extra?.Invoke();
            System.Threading.Thread.Sleep(paceMilliseconds);
        }
    }

    /// <summary>Steps for a number of frames whatever happens.</summary>
    public static void Run(int frames, Program[] programs, float dt = 1f / 60f, int paceMilliseconds = 1, Action? extra = null)
    {
        for (int i = 0; i < frames; i++)
        {
            foreach (Program program in programs)
            {
                program.Step(dt);
            }

            extra?.Invoke();
            System.Threading.Thread.Sleep(paceMilliseconds);
        }
    }

    /// <summary>Makes a server of <paramref name="server"/> and joins the others to it, until each has been accepted.</summary>
    public static void Connect(Program server, params Program[] clients)
    {
        int port = server.Replication.Host(0);
        Assert.True(port > 0, server.Net.Status);
        foreach (Program client in clients)
        {
            Assert.True(client.Replication.Join($"127.0.0.1:{port}"));
        }

        Program[] all = [server, .. clients];
        Pump(() => server.Replication.Connections.Count == clients.Length && clients.All(c => c.Replication.Connections.Count == 1), all);
    }

    public static Program[] With(Program server, params Program[] clients) => [server, .. clients];
}
