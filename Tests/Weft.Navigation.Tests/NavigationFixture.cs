using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Threading;
using Weft.Content.FileSystem;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Native.Tests;
using Weft.Physics;
using Weft.Reflection;
using System.Linq;
using Weft.Core.Logging;
using Xunit;

namespace Weft.Navigation.Tests;

/// <summary>Collects the log lines written while it is installed (the log is the process's: look for the text of the line a test expects).</summary>
internal sealed class LogCapture : ILogSink, IDisposable
{
    private readonly List<LogEntry> _entries = [];

    public LogCapture() => Log.AddSink(this);

    public void Write(in LogEntry entry)
    {
        lock (_entries)
        {
            _entries.Add(entry);
        }
    }

    /// <summary>How many lines of <paramref name="level"/> contain <paramref name="text"/>.</summary>
    public int Count(LogLevel level, string text)
    {
        lock (_entries)
        {
            return _entries.Count(e => e.Level == level && e.Message.Contains(text, StringComparison.Ordinal));
        }
    }

    public void Dispose() => Log.RemoveSink(this);
}

/// <summary>An ECS world, a physics world and a navigation system over a folder of files, with the helpers the tests build a level from: a floor, boxes, volumes and areas.</summary>
public abstract class NavigationFixture : IDisposable
{
    protected NavigationFixture()
    {
        NativeRequirements.Require(typeof(Weft.Native.Flecs.Ecs).Assembly, "flecs");
        NativeRequirements.Require(typeof(Weft.Native.Jolt.Jolt).Assembly, "jolt");
        NativeRequirements.Require(typeof(Weft.Native.Recast.Recast).Assembly, "recast");
        Root = Path.Combine(Path.GetTempPath(), "weft-nav-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
        Files = new VirtualFileSystem();
        Files.Mount("res://", new DirectorySource(Root, writable: true));
        Ecs = new World();
        Physics = new PhysicsWorld(Ecs, new PhysicsOptions { ThreadCount = 1, TempBufferBytes = 4 * 1024 * 1024, MaxBodies = 2048 });
        Navigation = new NavigationSystem(Ecs, Physics, Files);
    }

    protected string Root { get; }

    protected VirtualFileSystem Files { get; }

    protected World Ecs { get; }

    protected PhysicsWorld Physics { get; }

    protected NavigationSystem Navigation { get; }

    public virtual void Dispose()
    {
        Navigation.Dispose();
        Physics.Dispose();
        Ecs.Dispose();
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
            // A leftover temp folder is not a failure.
        }

        GC.SuppressFinalize(this);
    }

    /// <summary>An entity at <paramref name="position"/>.</summary>
    protected Entity Spawn(Double3 position, Quaternion? rotation = null)
    {
        Entity entity = Ecs.CreateEntity();
        Ecs.Set(entity, new Transform(position, rotation ?? Quaternion.Identity, Vector3.One));
        return entity;
    }

    /// <summary>A body of a box shape whose centre is <paramref name="center"/>.</summary>
    protected Entity AddBox(Double3 center, Vector3 half, MotionKind motion = MotionKind.Static)
    {
        Entity box = Spawn(center);
        Physics.AddBody(box, new BodyDesc { Shape = PhysicsShape.Box(half), Motion = motion });
        return box;
    }

    /// <summary>A static floor of <paramref name="size"/> metres each way whose top is at <paramref name="top"/>, centred at (x, z).</summary>
    protected Entity AddFloor(double x = 0, double z = 0, double top = 0, float size = 40) => AddBox(new Double3(x, top - 0.5, z), new Vector3(size / 2, 0.5f, size / 2));

    /// <summary>A static pillar 3 metres tall that stands on the floor at (x, z), <paramref name="side"/> metres wide.</summary>
    protected Entity AddPillar(double x, double z, float side = 4, double top = 0) => AddBox(new Double3(x, top + 1.5, z), new Vector3(side / 2, 1.5f, side / 2));

    /// <summary>A volume of 24 by 8 by 24 metres centred 3 metres above (x, z) with the cells and tiles the tests use, or <paramref name="settings"/>.</summary>
    protected Entity AddVolume(double x = 0, double z = 0, double y = 3, NavMeshVolume? settings = null)
    {
        Entity volume = Spawn(new Double3(x, y, z));
        Ecs.Set(volume, settings ?? Volume());
        return volume;
    }

    protected static NavMeshVolume Volume(float cell = 0.25f, int tile = 0, float size = 24) => new() { Size = new Vector3(size, 8, size), CellSize = cell, TileSize = tile };

    /// <summary>A box of ground with an area (<paramref name="area"/> 0 cuts a hole).</summary>
    protected Entity AddArea(Double3 center, Vector3 size, byte area, float cost = 0, Quaternion? rotation = null)
    {
        Entity entity = Spawn(center, rotation);
        Ecs.Set(entity, new NavArea { Size = size, Area = area, Cost = cost });
        return entity;
    }

    /// <summary>The frame as a session runs it: the physics world steps, the navigation system looks at its volumes and moves its agents, then the ECS world composes the transforms.</summary>
    protected void Frame()
    {
        Physics.Update(1f / 60);
        Navigation.Update(1f / 60);
        Ecs.Progress(1f / 60);
    }

    /// <summary>Bakes the volume now, on the calling thread, with the system's own gathering: the mesh as bytes.</summary>
    protected NavMeshData BakeData(Entity volume, int threads = 1)
    {
        Frame();
        return NavMeshBaker.Bake(Navigation.Gather(volume), new NavBakeOptions { MaxThreads = threads });
    }

    /// <summary>Bakes the volume now, writes it as <c>res://</c><paramref name="name"/> and loads it as the volume's mesh.</summary>
    protected uint BakeToFile(Entity volume, string name = "level.wnav")
    {
        NavMeshData data = BakeData(volume);
        File.WriteAllBytes(Path.Combine(Root, name), data.ToBytes());
        uint id = Navigation.Load("res://" + name);
        ref NavMeshVolume component = ref Ecs.Ensure<NavMeshVolume>(volume);
        component.NavMesh = id;
        Frame();
        return id;
    }

    /// <summary>Starts a bake on workers and runs frames until its mesh is in (or the deadline passes).</summary>
    protected void BakeAndWait(Entity volume)
    {
        Frame();
        Navigation.Bake(volume);
        WaitUntil(() => !Navigation.IsBaking(volume));
        Assert.True(Navigation.IsReady(volume));
    }

    /// <summary>Runs frames until <paramref name="done"/> is true; a bake takes as long as the machine takes, so the only limit is a deadline that a broken bake hits.</summary>
    protected void WaitUntil(Func<bool> done)
    {
        var clock = Stopwatch.StartNew();
        while (!done())
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(120), "the bake did not finish");
            Thread.Sleep(1);
            Frame();
        }
    }

    protected bool Find(Double3 from, Double3 to, out List<Double3> path, out bool partial, Entity volume = default, NavQueryOptions? options = null)
    {
        path = [];
        return Navigation.TryFindPath(from, to, path, out partial, volume, options);
    }

    protected static double LengthOf(IReadOnlyList<Double3> path)
    {
        double length = 0;
        for (int i = 1; i < path.Count; i++)
        {
            Double3 d = path[i] - path[i - 1];
            length += Math.Sqrt((d.X * d.X) + (d.Y * d.Y) + (d.Z * d.Z));
        }

        return length;
    }
}
