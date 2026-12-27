using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using Weft.Content;
using Weft.Core.Logging;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Reflection;
using Xunit;

namespace Weft.Navigation.Tests;

/// <summary>Dynamic volumes: meshes kept in a tile cache, carved by <see cref="NavObstacle"/>s that come, move and go while the game runs; and the version 2 <c>.wnav</c> file that holds them.</summary>
[Collection("Log")] // the log is the process's: a line another class writes on purpose must not count in this one
public sealed class ObstacleTests : NavigationFixture
{
    private static readonly Double3 West = new(-8, 0, 0);
    private static readonly Double3 East = new(8, 0, 0);

    private static NavMeshVolume DynamicVolume(int tile = 0) => Volume(tile: tile) with { Dynamic = true };

    /// <summary>An open floor under a dynamic volume whose mesh is loaded.</summary>
    private Entity Level(NavMeshVolume? settings = null)
    {
        AddFloor();
        Entity volume = AddVolume(settings: settings ?? DynamicVolume());
        _ = BakeToFile(volume);
        return volume;
    }

    private Entity AddObstacle(Double3 centre, NavObstacle obstacle, Quaternion? rotation = null)
    {
        Entity entity = Spawn(centre, rotation);
        Ecs.Set(entity, obstacle);
        return entity;
    }

    private static NavObstacle Block => new() { Shape = NavObstacleShape.Box, Size = new Vector3(4, 2, 4) };

    private void Settle(Entity volume, int most = 400)
    {
        Frame();
        for (int i = 0; i < most && !Navigation.ObstaclesUpToDate(volume); i++)
        {
            Frame();
        }

        Assert.True(Navigation.ObstaclesUpToDate(volume), "the mesh did not take in the obstacles");
    }

    private double PathLength(Double3 from, Double3 to)
    {
        Assert.True(Find(from, to, out List<Double3> path, out bool partial));
        Assert.False(partial);
        return LengthOf(path);
    }

    private bool PathIsStraight(Double3 from, Double3 to)
    {
        Assert.True(Find(from, to, out List<Double3> path, out _));
        return path.Count == 2;
    }

    [Fact]
    public void ABoxAcrossTheWayMakesThePathGoRoundAndMovingItAwayOpensTheStraightWayAgain()
    {
        Entity volume = Level();
        Frame();
        Assert.True(PathIsStraight(West, East));

        Entity block = AddObstacle(new Double3(0, 1, 0), Block);
        Settle(volume);

        Assert.True(PathLength(West, East) > 16.6, "the path goes through the box");
        Assert.False(Navigation.TryNearestPoint(new Double3(0, 0, 0), out _, new Vector3(0.2f, 3, 0.2f)), "there is ground inside the box");

        // Moved 10 metres aside, its old place is open and its new one is closed.
        Ecs.Set(block, Transform.At(new Double3(0, 1, 9)));
        Settle(volume);

        Assert.True(PathIsStraight(West, East));
        Assert.True(Navigation.TryNearestPoint(new Double3(0, 0, 0), out _, new Vector3(0.2f, 3, 0.2f)));
        Assert.False(Navigation.TryNearestPoint(new Double3(0, 0, 9), out _, new Vector3(0.2f, 3, 0.2f)));
        Assert.Equal(1, Navigation.ObstacleCount(volume));

        // Taken away (the entity goes), nothing is left.
        Ecs.Destroy(block);
        Settle(volume);
        Assert.Equal(0, Navigation.ObstacleCount(volume));
        Assert.True(Navigation.TryNearestPoint(new Double3(0, 0, 9), out _, new Vector3(0.2f, 3, 0.2f)));
    }

    [Fact]
    public void ACylinderCarvesAHoleOfItsRadiusAndAMovementUnderAThresholdIsLeftAlone()
    {
        Entity volume = Level();
        Entity post = AddObstacle(new Double3(0, 1, 0), new NavObstacle { Radius = 1.5f, Height = 2 });
        Settle(volume);

        Assert.False(Navigation.TryNearestPoint(new Double3(0, 0, 0), out _, new Vector3(0.2f, 3, 0.2f)));
        Assert.True(Navigation.TryNearestPoint(new Double3(0, 0, 3), out _, new Vector3(0.2f, 3, 0.2f)));
        int rebuilt = 0;
        Ecs.Set(post, Transform.At(new Double3(0.05, 1, 0)));
        for (int i = 0; i < 5; i++)
        {
            Frame();
            rebuilt += Navigation.TilesRebuilt;
        }

        Assert.Equal(0, rebuilt);

        Ecs.Set(post, Transform.At(new Double3(0.5, 1, 0)));
        Frame();
        Assert.True(Navigation.TilesRebuilt > 0);
    }

    [Fact]
    public void ABoxIsTurnedByItsEntitysYaw()
    {
        Entity volume = Level();
        // 8 long and half a metre wide, turned so that its long side runs along the diagonal (1, 0, 1).
        _ = AddObstacle(new Double3(0, 1, 0), new NavObstacle { Shape = NavObstacleShape.Box, Size = new Vector3(8, 2, 0.5f) }, Quaternion.CreateFromAxisAngle(Vector3.UnitY, -MathF.PI / 4));
        Settle(volume);

        var along = new Double3(2.5, 0, 2.5);
        var across = new Double3(2.5, 0, -2.5);
        Assert.False(Navigation.TryNearestPoint(along, out _, new Vector3(0.1f, 3, 0.1f)), "the long side is not where the entity's turn puts it");
        Assert.True(Navigation.TryNearestPoint(across, out _, new Vector3(0.1f, 3, 0.1f)));
    }

    [Fact]
    public void MoreThanSixtyFourChangesInOneFrameAreAllAppliedOverTheNextUpdates()
    {
        Entity volume = Level();
        Frame();

        // A fence of a hundred posts across the floor, each a different obstacle: more requests than the tile cache keeps at once.
        for (int i = 0; i < 100; i++)
        {
            _ = AddObstacle(new Double3(0, 1, -10 + (i * 0.2)), new NavObstacle { Radius = 0.5f, Height = 2 });
        }

        Frame();
        Assert.Equal(100, Navigation.ObstacleCount(volume));
        Assert.False(Navigation.ObstaclesUpToDate(volume), "a hundred obstacles cannot be applied in one frame of four tiles");
        int frames = 0;
        while (!Navigation.ObstaclesUpToDate(volume) && frames++ < 1000)
        {
            Assert.True(Navigation.TilesRebuilt <= Navigation.TilesPerUpdate);
            Frame();
        }

        Settle(volume);

        // Every post is in: the fence has no gap, so the way from west to east goes round its end (from z = 10.4 to the edge of the volume), not through it.
        Assert.True(PathLength(West, East) > 20, "the fence has a gap");
        Assert.False(Navigation.TryNearestPoint(new Double3(0, 0, -9.9), out _, new Vector3(0.1f, 3, 0.1f)));
        Assert.False(Navigation.TryNearestPoint(new Double3(0, 0, 9.7), out _, new Vector3(0.1f, 3, 0.1f)));
    }

    [Fact]
    public void AnUpdateRebuildsNoMoreTilesThanTheBudgetAndSpreadsTheRestOverFrames()
    {
        Entity volume = Level(DynamicVolume(tile: 16));
        Navigation.TilesPerUpdate = 1;
        Frame();

        // 4 by 4 metres at the corner of four tiles of 4 metres.
        _ = AddObstacle(new Double3(0, 1, 0), Block);
        Frame();
        int frames = 1;
        int total = Navigation.TilesRebuilt;
        while (!Navigation.ObstaclesUpToDate(volume) && frames < 50)
        {
            Frame();
            frames++;
            Assert.True(Navigation.TilesRebuilt <= 1, $"{Navigation.TilesRebuilt} tiles in one update");
            total += Navigation.TilesRebuilt;
        }

        Assert.True(Navigation.ObstaclesUpToDate(volume));
        Assert.True(frames >= 4, $"the obstacle touches four tiles and only {frames} frames went by");
        Assert.True(total >= 4);
        Assert.True(PathLength(West, East) > 16.6);

        // With room for plenty the same kind of change is one frame's work.
        Navigation.TilesPerUpdate = 16;
        _ = AddObstacle(new Double3(8, 1, 8), Block);
        Frame();
        Frame();
        Assert.True(Navigation.ObstaclesUpToDate(volume));
    }

    [Fact]
    public void AnObstacleInAVolumeThatIsNotDynamicIsIgnoredAndSaidSoOnce()
    {
        using var log = new LogCapture();
        AddFloor();
        Entity volume = AddVolume();
        _ = BakeToFile(volume);
        Entity block = AddObstacle(new Double3(0, 1, 0), Block);

        for (int i = 0; i < 10; i++)
        {
            Frame();
        }

        Assert.True(PathIsStraight(West, East));
        Assert.Equal(0, Navigation.ObstacleCount(volume));
        Assert.Equal(1, log.Count(LogLevel.Warning, $"the NavObstacle {block.Id} is in the volume {volume.Id}, whose mesh is not dynamic"));
    }

    [Fact]
    public void ObstaclesAreMadeAgainInAMeshThatReplacesTheOneTheyWereGiven()
    {
        AddFloor();
        Entity volume = AddVolume(settings: DynamicVolume());
        BakeAndWait(volume);
        Frame();
        _ = AddObstacle(new Double3(0, 1, 0), Block);
        Settle(volume);
        Assert.True(PathLength(West, East) > 16.6);

        BakeAndWait(volume);
        Settle(volume);

        Assert.Equal(1, Navigation.ObstacleCount(volume));
        Assert.True(PathLength(West, East) > 16.6);
    }

    [Fact]
    public void ADynamicVolumeThatBakesOnStartMakesATileCacheMeshOnAWorker()
    {
        AddFloor();
        Entity volume = AddVolume(settings: DynamicVolume() with { BakeOnStart = true });
        Frame();
        WaitUntil(() => Navigation.IsReady(volume));
        _ = AddObstacle(new Double3(0, 1, 0), Block);

        Settle(volume);

        Assert.True(PathLength(West, East) > 16.6);
    }

    [Theory]
    [InlineData(NavObstacleShape.Box)]
    [InlineData(NavObstacleShape.Cylinder)]
    public void AnObstacleBiggerThanTheVolumeTakesTheWholeMesh(NavObstacleShape shape)
    {
        AddFloor();
        Entity volume = AddVolume(settings: Volume() with { Dynamic = true, TileSize = 48 });
        BakeAndWait(volume);
        Assert.NotNull(Navigation.NearestPoint(default));
        Entity obstacle = Spawn(default);
        Ecs.Set(obstacle, new NavObstacle { Shape = shape, Size = new Vector3(1e30f), Radius = 1e30f, Height = 1e30f });

        WaitUntil(() => Navigation.ObstacleCount(volume) == 1 && Navigation.ObstaclesUpToDate(volume));

        Assert.Null(Navigation.NearestPoint(default));
    }

    [Fact]
    public void AFrameWithAgentsObstaclesAndAreasMakesNoGarbage()
    {
        AddFloor();
        Entity volume = AddVolume(settings: Volume() with { Dynamic = true });
        BakeAndWait(volume);
        AddArea(new Double3(5, 0, 5), new Vector3(2), 3, cost: 4);
        for (int i = 0; i < 5; i++)
        {
            Ecs.Set(Spawn(new Double3(-8 + i, 0, 8)), new NavObstacle());
            Entity agent = Spawn(new Double3(-8, 0, (2 * i) - 6));
            Ecs.Set(agent, default(NavAgent));
            Frame();
            Assert.True(Navigation.SetDestination(agent, new Double3(8, 0, (2 * i) - 6)));
        }

        WaitUntil(() => Navigation.ObstaclesUpToDate(volume));
        for (int i = 0; i < 30; i++)
        {
            Navigation.Update(1f / 60);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
        {
            Navigation.Update(1f / 60);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void AnObstacleFarFromTheVolumeIsNotInIt()
    {
        Entity volume = Level();
        _ = AddObstacle(new Double3(50, 1, 50), Block);

        Frame();
        Frame();

        Assert.Equal(0, Navigation.ObstacleCount(volume));
    }

    // ---- The file --------------------------------------------------------------------------------------------------------------

    [Fact]
    public void ADynamicMeshIsAVersionTwoFileThatRoundTripsAndAStaticOneStaysVersionOne()
    {
        AddFloor();
        AddBox(new Double3(0, 1.5, 0), new Vector3(0.25f, 1.5f, 6));
        Entity dynamic = AddVolume(settings: DynamicVolume());
        NavMeshData data = BakeData(dynamic);

        byte[] bytes = data.ToBytes();
        NavMeshData back = NavMeshData.Parse(bytes);

        Assert.Equal(2, bytes[4]);
        Assert.True(data.IsDynamic && back.IsDynamic);
        Assert.True(data.LayerCount >= 4, "a layer for every tile with ground");
        Assert.Equal(data.LayerCount, back.LayerCount);
        Assert.True(back.Settings.Dynamic);
        Assert.Equal(data.Settings, back.Settings);
        Assert.Equal(bytes, back.ToBytes());
        for (int i = 0; i < data.LayerCount; i++)
        {
            Assert.Equal(data.Layers[i], back.Layers[i]);
        }

        Ecs.Set(dynamic, Volume());
        NavMeshData plain = BakeData(dynamic);
        Assert.False(plain.IsDynamic);
        Assert.Equal(1, plain.ToBytes()[4]);
        Assert.False(NavMeshData.Parse(plain.ToBytes()).Settings.Dynamic);
    }

    [Fact]
    public void ADynamicBakeIsTheSameBytesWhateverTheNumberOfThreads()
    {
        AddFloor();
        AddBox(new Double3(0, 1.5, 0), new Vector3(0.25f, 1.5f, 6));
        Entity volume = AddVolume(settings: DynamicVolume(tile: 24));

        byte[] one = BakeData(volume, threads: 1).ToBytes();
        byte[] many = BakeData(volume, threads: 4).ToBytes();

        Assert.Equal(one, many);
    }

    [Fact]
    public void AVersionOneFileLoadsInAnEngineThatKnowsVersionTwoAndALoadedDynamicFileCarvesLikeABakedOne()
    {
        AddFloor();
        Entity volume = AddVolume();
        NavMeshData plain = BakeData(volume);
        byte[] v1 = plain.ToBytes();
        Assert.Equal(1, v1[4]);

        NavMeshData read = NavMeshData.Parse(v1);
        Assert.False(read.IsDynamic);
        Assert.Equal(plain.Mesh.ToArray(), read.Mesh.ToArray());

        // A file of a dynamic mesh that a game ships is a mesh the obstacles carve as soon as it is loaded.
        Ecs.Set(volume, DynamicVolume());
        File.WriteAllBytes(Path.Combine(Root, "dyn.wnav"), BakeData(volume).ToBytes());
        Ecs.Set(volume, DynamicVolume() with { NavMesh = Navigation.Load("res://dyn.wnav") });
        _ = AddObstacle(new Double3(0, 1, 0), Block);
        Frame();
        Settle(volume);

        Assert.True(Navigation.IsReady(volume));
        Assert.True(PathLength(West, East) > 16.6);
    }

    [Fact]
    public void AFileWhoseLayersAreCutShortOrBentIsRefusedWithAReason()
    {
        AddFloor();
        Entity volume = AddVolume(settings: DynamicVolume());
        byte[] good = BakeData(volume).ToBytes();
        NavMeshData parsed = NavMeshData.Parse(good);
        int layersAt = NavMeshData.HeaderSize;
        Assert.Equal((uint)parsed.LayerCount, BitConverter.ToUInt32(good, layersAt + 0));

        Assert.Contains("layer", Assert.Throws<ContentException>(() => NavMeshData.Parse(good.AsSpan(0, good.Length - 3))).Message);
        Assert.Contains("no list of layers", Assert.Throws<ContentException>(() => NavMeshData.Parse(good.AsSpan(0, NavMeshData.HeaderSize + 2))).Message);

        byte[] many = [.. good];
        BitConverter.GetBytes(uint.MaxValue).CopyTo(many, layersAt);
        Assert.Contains("too short for them", Assert.Throws<ContentException>(() => NavMeshData.Parse(many)).Message);

        byte[] extra = [.. good, 1, 2, 3, 4];
        Assert.Contains("follow its last layer", Assert.Throws<ContentException>(() => NavMeshData.Parse(extra)).Message);
    }
}
