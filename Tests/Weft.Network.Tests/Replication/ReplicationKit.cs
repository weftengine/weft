using System;
using System.Diagnostics;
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
    public Program(string gameVersion = "", int tickRate = 30, float delay = 0.1f, int bandwidth = ReplicationSystem.DefaultBandwidth, VirtualFileSystem? files = null, AssetDatabase? assets = null)
    {
        NativeRequirements.Require(typeof(Weft.Native.Net.Net).Assembly, "weft_net");
        NativeRequirements.Require(typeof(Weft.Native.Flecs.Ecs).Assembly, "flecs");
        World = new World { Files = files, Assets = assets };
        World.RegisterAssetType("thing", handle => handle == 0 ? null : new AssetRef($"res://things/{handle}.bin", new AssetUid(1000 + handle)), reference => (uint)(reference.Uid.Value - 1000));
        Net = new NetSystem();
        Replication = new ReplicationSystem(World, Net, new ReplicationOptions { GameVersion = gameVersion, TickRate = tickRate, InterpolationDelay = delay, Bandwidth = bandwidth });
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
