using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Core.Numerics;
using Weft.Physics;
using Weft.Reflection;
using Xunit;

namespace Weft.Navigation.Tests;

/// <summary>A navigation mesh is baked from the static collision of the physics world: what is ground, what is in the way, and what is ignored.</summary>
public sealed class BakeTests : NavigationFixture
{
    private static readonly Double3 West = new(-8, 0, 0);
    private static readonly Double3 East = new(8, 0, 0);

    [Fact]
    public void AFloorWithAPillarGivesAPathRoundThePillar()
    {
        AddFloor();
        AddPillar(0, 0);
        Entity volume = AddVolume();
        BakeToFile(volume);

        Assert.True(Find(West, East, out List<Double3> path, out bool partial));

        Assert.False(partial);
        Assert.True(path.Count >= 3, "a path round something turns");
        Assert.InRange(path[0].X, -8.5, -7.5);
        Assert.InRange(path[^1].X, 7.5, 8.5);
        Assert.Contains(path, p => Math.Abs(p.Z) > 2.2); // it leaves the pillar's 4 by 4 metres (and an agent's radius) to one side
        Assert.All(path, p => Assert.True(Math.Abs(p.X) > 2.3 || Math.Abs(p.Z) > 2.3, "no point is inside the pillar"));
        Assert.InRange(LengthOf(path), 16.5, 22);
        Assert.False(Navigation.IsReachable(West, new Double3(0, 3, 0))); // the pillar's top is ground of its own, 3 metres up: no step leads to it
    }

    [Fact]
    public void ABodyThatMovesIsNotGroundAndAKinematicOneOnlyCountsWhenAskedTo()
    {
        AddFloor();
        AddBox(new Double3(0, 1, 0), new Vector3(1, 1, 1), MotionKind.Dynamic);
        Entity volume = AddVolume();
        Frame();
        int floorOnly = Navigation.Gather(volume).TriangleCount;
        Assert.Equal(4, floorOnly); // the floor's box, nothing else: the two faces that touch the volume (its sides are 20 metres away), two triangles each
        AddBox(new Double3(5, 1, 5), new Vector3(1, 1, 1), MotionKind.Kinematic);
        Frame();

        Assert.Equal(floorOnly, Navigation.Gather(volume).TriangleCount);

        Navigation.IncludeKinematic = true;
        Assert.Equal(floorOnly + 12, Navigation.Gather(volume).TriangleCount);

        // The dynamic box did not block the walk: the path is a straight line.
        BakeToFile(volume);
        Assert.True(Find(West, East, out List<Double3> path, out _));
        Assert.All(path, p => Assert.InRange(p.Z, -0.01, 0.01));
        Assert.InRange(LengthOf(path), 15.9, 16.1);
    }

    [Fact]
    public void ASensorIsNotGround()
    {
        AddFloor();
        Entity zone = Spawn(new Double3(0, 1, 0));
        Physics.AddBody(zone, new BodyDesc { Shape = PhysicsShape.Box(new Vector3(2, 1, 2)), Motion = MotionKind.Static, IsSensor = true });
        Entity volume = AddVolume();
        Frame();

        Assert.Equal(4, Navigation.Gather(volume).TriangleCount);
    }

    [Fact]
    public void AnAreaOfZeroCutsAHoleThatThePathAvoids()
    {
        AddFloor();
        AddArea(new Double3(0, 0, 0), new Vector3(4, 4, 4), area: 0);
        Entity volume = AddVolume();
        BakeToFile(volume);

        Assert.True(Find(West, East, out List<Double3> path, out _));

        Assert.True(path.Count >= 3);
        Assert.All(path, p => Assert.True(Math.Abs(p.X) > 2.3 || Math.Abs(p.Z) > 2.3, "the path stays out of the cut and an agent's radius from it"));
        Assert.False(Navigation.TryNearestPoint(new Double3(0, 0, 0), out Double3 inside, new Vector3(0.5f, 1, 0.5f)), $"nothing walkable near the middle of the cut ({inside})");
        Assert.True(Navigation.TryNearestPoint(new Double3(0, 0, 0), out inside, new Vector3(4, 1, 4)));
        Assert.True(Math.Abs(inside.X) > 2.3 || Math.Abs(inside.Z) > 2.3);
    }

    [Fact]
    public void AnAreaOfTheYawOfItsEntityIsCutWhereItIsTurned()
    {
        AddFloor();

        // 12 metres long and 1 wide along its own X; turned a quarter it lies along Z, across the way from west to east.
        AddArea(new Double3(0, 0, 0), new Vector3(12, 4, 1), area: 0, rotation: Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2));
        Entity volume = AddVolume();
        BakeToFile(volume);

        Assert.True(Find(West, East, out List<Double3> path, out _));

        // Along Z the wall would have been (almost) a metre-wide strip from z = -6 to 6; turned back it would not be in the way at all.
        Assert.Contains(path, p => Math.Abs(p.Z) > 5);
        Assert.True(LengthOf(path) > 18);
    }

    [Fact]
    public void ACostAreaMakesThePathGoRoundWhenTheDetourIsCheaperAndThroughWhenItIsNot()
    {
        AddFloor();

        // 4 metres wide along X and 12 along Z: crossing it is 4 metres at its cost, going round it about 5 metres more.
        Entity swamp = AddArea(new Double3(0, 0, 0), new Vector3(4, 4, 12), area: 2, cost: 10);
        Entity volume = AddVolume();
        BakeToFile(volume);

        Assert.True(Find(West, East, out List<Double3> expensive, out _));
        Assert.Contains(expensive, p => Math.Abs(p.Z) > 5.5);

        // Cheap enough: the straight line wins.
        Ecs.Set(swamp, new NavArea { Size = new Vector3(4, 4, 12), Area = 2, Cost = 1.2f });
        Frame();
        Assert.True(Find(West, East, out List<Double3> cheap, out _));
        Assert.Equal(2, cheap.Count);
        Assert.InRange(LengthOf(cheap), 15.9, 16.1);

        // The costs of a query replace the volume's, and an area can be left out altogether.
        Assert.True(Find(West, East, out List<Double3> asked, out _, options: new NavQueryOptions { AreaCosts = new Dictionary<int, float> { [2] = 50 } }));
        Assert.Contains(asked, p => Math.Abs(p.Z) > 5.5);
        Assert.True(Find(West, East, out List<Double3> avoided, out _, options: new NavQueryOptions { ExcludeAreas = [2] }));
        Assert.Contains(avoided, p => Math.Abs(p.Z) > 5.5);
    }

    [Fact]
    public void AVolumeWithNothingInItGivesAnEmptyMeshAndNoPath()
    {
        Entity volume = AddVolume();
        Frame();
        Assert.Equal(0, Navigation.Gather(volume).TriangleCount);

        NavMeshData data = NavMeshBaker.Bake(Navigation.Gather(volume));

        Assert.True(data.Mesh.Length > 0);
        BakeToFile(volume);
        Assert.True(Navigation.IsReady(volume));
        Assert.False(Find(West, East, out List<Double3> path, out _));
        Assert.Empty(path);
    }

    [Fact]
    public void AVolumeThatWouldNeedTooManyTilesIsRefusedWithAReason()
    {
        AddFloor();
        Entity volume = AddVolume(settings: new NavMeshVolume { Size = new Vector3(4000, 8, 4000), CellSize = 0.05f, TileSize = 8 });
        Frame();

        NavigationException e = Assert.Throws<NavigationException>(() => _ = Navigation.Gather(volume));

        Assert.Contains("too big", e.Message);
    }
}
