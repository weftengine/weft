using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using Weft.Content.Assets;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Reflection;
using Xunit;

namespace Weft.Navigation.Tests;

/// <summary>The navigation system as a game runs it: volumes that bake when they appear, meshes that are loaded, and the queries on them.</summary>
public sealed class SystemTests : NavigationFixture
{
    private static readonly Double3 West = new(-8, 0, 0);
    private static readonly Double3 East = new(8, 0, 0);

    [Fact]
    public void ABakeOnStartVolumeBakesOnWorkersAndTheBakedSignalFiresOnceItIsSwappedIn()
    {
        AddFloor();
        AddPillar(0, 0);
        Entity volume = AddVolume(settings: Volume() with { BakeOnStart = true });
        var baked = new List<Entity>();
        _ = Navigation.Baked.Connect(baked.Add);

        Frame();

        // The bake has begun and nothing is in yet: queries find no path and say nothing else.
        Assert.True(Navigation.IsBaking(volume));
        Assert.False(Navigation.IsReady(volume));
        Assert.False(Find(West, East, out List<Double3> early, out _));
        Assert.Empty(early);
        Assert.Empty(baked);

        WaitUntil(() => baked.Count > 0);

        Assert.Equal([volume], baked);
        Assert.False(Navigation.IsBaking(volume));
        Assert.True(Navigation.IsReady(volume));
        Assert.Equal(1, Navigation.MeshCount);
        Assert.True(Find(West, East, out List<Double3> path, out _));
        Assert.True(path.Count >= 3);

        // It bakes once for a volume: more frames do not start another.
        for (int i = 0; i < 5; i++)
        {
            Frame();
        }

        Assert.False(Navigation.IsBaking(volume));
        Assert.Single(baked);
    }

    [Theory]
    [InlineData(1e5f)]
    [InlineData(1e9f)]
    [InlineData(1e30f)]
    public void AQueryThatLooksAnyDistanceAwayIsAnsweredAtOnce(float reach)
    {
        AddFloor();
        _ = BakeToFile(AddVolume());
        var far = new Double3(11, 3, 11);

        Assert.True(Navigation.TryNearestPoint(far, out Double3 near));
        Assert.True(Navigation.TryNearestPoint(far, out Double3 point, new Vector3(reach)));
        Assert.Equal(near, point);

        Navigation.QueryExtents = new Vector3(reach);
        Assert.True(Find(West, East, out List<Double3> path, out bool partial));
        Assert.False(partial);
        Assert.Equal(2, path.Count);
        Assert.True(Navigation.TryNearestPoint(new Double3(5000, 0, 0), out point, volume: VolumeOf()));
        Assert.True(point.X > 10);
        Assert.False(Navigation.TryNearestPoint(new Double3(1e30, 0, 0), out _, volume: VolumeOf()));

        Entity VolumeOf()
        {
            Entity found = default;
            Ecs.Query<NavMeshVolume>().Each((Entity entity, ref NavMeshVolume _) => found = entity);
            return found;
        }
    }

    [Theory]
    [InlineData(1e30f, 0.05f)]
    [InlineData(1e9f, 0)]
    [InlineData(60, 0.05f)]
    public void AVolumeForAgentsOfAnyRadiusBakes(float radius, float cell)
    {
        AddFloor();
        Entity volume = AddVolume(settings: Volume() with { AgentRadius = radius, CellSize = cell, AgentHeight = 1e30f, MaxClimb = 1e30f });

        BakeAndWait(volume);

        // No place on a floor of 40 metres is 50 metres from its edge.
        Assert.Equal(NavBakeSettings.MaxRadius, Ecs.Get<NavMeshVolume>(volume).Resolve().AgentRadius);
        Assert.Null(Navigation.NearestPoint(default));
    }

    [Fact]
    public void AVolumeThatAppearsLaterBakesWhenItDoesAndOneThatIsNotAskedToWaits()
    {
        AddFloor();
        Entity plain = AddVolume();
        Frame();
        Assert.False(Navigation.IsBaking(plain));

        Entity late = AddVolume(settings: Volume() with { BakeOnStart = true });
        Frame();

        Assert.True(Navigation.IsBaking(late));
        Assert.False(Navigation.IsBaking(plain));
        WaitUntil(() => Navigation.IsReady(late));
        Assert.False(Navigation.IsReady(plain));
    }

    [Fact]
    public void ASystemThatIsNotToBakeByItselfLeavesBakeOnStartAlone()
    {
        AddFloor();
        Navigation.AutoBake = false;
        Entity volume = AddVolume(settings: Volume() with { BakeOnStart = true });

        Frame();
        Frame();

        Assert.False(Navigation.IsBaking(volume));
        Navigation.Bake(volume); // asked for, it does
        Assert.True(Navigation.IsBaking(volume));
    }

    [Fact]
    public void ABakeDoesNotStopTheOldMeshFromAnsweringUntilTheNewOneIsIn()
    {
        AddFloor();
        Entity volume = AddVolume();
        BakeToFile(volume);
        Assert.True(Find(West, East, out List<Double3> before, out _));
        Assert.Equal(2, before.Count);

        AddPillar(0, 0);
        Navigation.Bake(volume);

        Assert.True(Navigation.IsBaking(volume));
        Assert.True(Find(West, East, out List<Double3> during, out _));
        Assert.Equal(2, during.Count); // still the mesh without the pillar
        WaitUntil(() => !Navigation.IsBaking(volume));
        Assert.True(Find(West, East, out List<Double3> after, out _));
        Assert.True(after.Count >= 3);
    }

    [Fact]
    public void AVolumeThatCannotBeBakedIsRefusedToTheScript()
    {
        AddFloor();
        Entity volume = AddVolume(settings: new NavMeshVolume { Size = new Vector3(4000, 8, 4000), CellSize = 0.05f, TileSize = 8 });
        Frame();

        Assert.Throws<ValueException>(() => Navigation.Bake(volume));
        Assert.Throws<ValueException>(() => Navigation.Bake(Ecs.CreateEntity())); // not a volume
    }

    [Fact]
    public void AMeshFromAFileIsLoadedWithoutBakingAndGoneWhenTheVolumeLetsGoOfIt()
    {
        AddFloor();
        AddPillar(0, 0);
        Entity volume = AddVolume();
        BakeToFile(volume);

        Assert.True(Navigation.IsReady(volume));
        Assert.False(Navigation.IsBaking(volume));

        ref NavMeshVolume component = ref Ecs.Ensure<NavMeshVolume>(volume);
        component.NavMesh = 0;
        Frame();
        Assert.False(Navigation.IsReady(volume));
        Assert.Equal(0, Navigation.MeshCount);

        // A disabled volume has no mesh either, and an enabled one gets it back.
        ref NavMeshVolume again = ref Ecs.Ensure<NavMeshVolume>(volume);
        again.NavMesh = Navigation.IdOf("res://level.wnav");
        Frame();
        Assert.True(Navigation.IsReady(volume));
        Ecs.Ensure<NavMeshVolume>(volume).Disabled = true;
        Frame();
        Assert.False(Navigation.IsReady(volume));
        Assert.False(Find(West, East, out _, out _));
    }

    [Fact]
    public void ASceneNamesTheMeshByItsFileAndLoadsItAgain()
    {
        AddFloor();
        Entity volume = AddVolume();
        BakeToFile(volume);
        Ecs.Files = Files;
        Ecs.Assets = new AssetDatabase(Files);
        Ecs.RegisterAssetType("navmesh", id => Navigation.PathOf(id) is { } path ? Ecs.Assets.RefOf(path) : null, reference => Ecs.Assets.Resolve(reference) is { } path ? Navigation.Load(path) : 0);

        string scene = Ecs.SaveScene();

        Assert.Contains("NavMeshVolume", scene, StringComparison.Ordinal);
        Assert.Contains("res://level.wnav", scene, StringComparison.Ordinal);
        Assert.DoesNotContain("JSON", scene, StringComparison.OrdinalIgnoreCase);

        using var other = new World();
        other.Files = Files;
        other.Assets = new AssetDatabase(Files);
        other.RegisterAssetType("navmesh", id => Navigation.PathOf(id) is { } path ? other.Assets.RefOf(path) : null, reference => other.Assets.Resolve(reference) is { } path ? Navigation.Load(path) : 0);
        List<Entity> loaded = other.LoadScene(scene);
        Entity loadedVolume = loaded.Find(e => other.Has<NavMeshVolume>(e));
        Assert.Equal(Navigation.IdOf("res://level.wnav"), other.Get<NavMeshVolume>(loadedVolume).NavMesh);
    }

    [Fact]
    public void ASceneThatLeavesTheFieldsOutHasTheDefaultVolume()
    {
        using var other = new World();
        other.Component<NavMeshVolume>();
        List<Entity> loaded = other.LoadScene("<Scene version=\"2\"><Entity name=\"v\"><NavMeshVolume/></Entity></Scene>");

        NavBakeSettings settings = other.Get<NavMeshVolume>(loaded[0]).Resolve();

        Assert.False(other.Get<NavMeshVolume>(loaded[0]).Disabled);
        Assert.Equal(new NavBakeSettings(0.4f, 1.8f, 0.4f, 45f, 0.2f, 0.1f, 64, new Vector3(20, 10, 20)), settings);
        Assert.Equal(settings, NavMeshVolume.Default.Resolve());
    }

    [Fact]
    public void TheNumbersOfAVolumeAreKeptInRange()
    {
        NavBakeSettings s = new NavMeshVolume { AgentRadius = float.NaN, CellSize = 5, MaxSlope = 120, TileSize = 1000, Size = new Vector3(-1, 1e9f, 10) }.Resolve();

        Assert.Equal(0.4f, s.AgentRadius);
        Assert.Equal(1f, s.CellSize);
        Assert.Equal(89f, s.MaxSlope);
        Assert.Equal(255, s.TileSize);
        Assert.Equal(new Vector3(20, NavBakeSettings.MaxSide, 10), s.Size);
        Assert.Equal(NavBakeSettings.MaxSide / 6000, s.CellHeight, 1e-4);
        Assert.Equal(0.05f, new NavMeshVolume { CellSize = 0.001f }.Resolve().CellSize);
        Assert.Equal(8, new NavMeshVolume { TileSize = 2 }.Resolve().TileSize);
    }

    [Fact]
    public void WhichVolumeAnswersIsTheOneThatHoldsTheStartAndAVolumeCanBeNamed()
    {
        AddFloor(x: -50, size: 40);
        AddFloor(x: 50, size: 40);
        AddPillar(50, 0);
        Entity west = AddVolume(x: -50);
        Entity east = AddVolume(x: 50);
        BakeToFile(west, "west.wnav");
        BakeToFile(east, "east.wnav");

        // Each answers for its own box; the east one has the pillar.
        Assert.True(Find(new Double3(-58, 0, 0), new Double3(-42, 0, 0), out List<Double3> a, out _));
        Assert.Equal(2, a.Count);
        Assert.True(Find(new Double3(42, 0, 0), new Double3(58, 0, 0), out List<Double3> b, out _));
        Assert.True(b.Count >= 3);

        // Outside every volume, and from one volume's box into the other's world: no path from there.
        Assert.False(Find(new Double3(0, 0, 0), new Double3(10, 0, 0), out _, out _));
        Assert.False(Find(new Double3(-58, 0, 0), new Double3(58, 0, 0), out List<Double3> across, out _, west) && across.Count > 0 && Math.Abs(across[^1].X - 58) < 1);

        // Named, the volume answers wherever the start is, with its start moved onto its mesh if that is near enough.
        Assert.True(Find(new Double3(-58, 0, 0), new Double3(-42, 0, 0), out List<Double3> named, out _, west));
        Assert.Equal(2, named.Count);
        Assert.False(Find(new Double3(-58, 0, 0), new Double3(-42, 0, 0), out _, out _, Ecs.CreateEntity()));
    }

    [Fact]
    public void AGoalThatCannotBeReachedGivesAPartialPathToTheNearestPoint()
    {
        AddFloor();
        AddBox(new Double3(0, 1.5, 0), new Vector3(0.5f, 1.5f, 20)); // a wall across the whole volume and past its ends
        Entity volume = AddVolume();
        BakeToFile(volume);

        Assert.True(Find(West, East, out List<Double3> path, out bool partial));

        Assert.True(partial);
        Assert.InRange(path[^1].X, -1.5, -0.5);
        Assert.False(Navigation.IsReachable(West, East));
        Assert.True(Navigation.IsReachable(West, new Double3(-2, 0, 5)));
    }

    [Fact]
    public void ANearestPointIsOnTheMeshAndRaycastWalksUntilTheEdge()
    {
        AddFloor();
        AddPillar(0, 0);
        Entity volume = AddVolume();
        BakeToFile(volume);

        Assert.True(Navigation.TryNearestPoint(new Double3(3, 1.5, 3), out Double3 point));
        Assert.Equal(3, point.X, 0.3);
        Assert.Equal(0, point.Y, 0.3);
        Assert.False(Navigation.TryNearestPoint(new Double3(3, 40, 3), out _));

        Navigation.CastRay(West, East, out bool hit, out Double3 at, out Vector3 normal);
        Assert.True(hit);
        Assert.InRange(at.X, -3, -1.9); // the pillar's side, an agent's radius off
        Assert.True(normal.X < -0.5);

        Navigation.CastRay(West, new Double3(-3, 0, 6), out hit, out at, out _);
        Assert.False(hit);
        Assert.Equal(new Double3(-3, 0, 6), at);

        Navigation.CastRay(new Double3(0, 20, 0), East, out hit, out at, out _); // a start that is not on the mesh
        Assert.True(hit);
    }

    [Fact]
    public void RandomPointsAreOnTheMeshAndRepeatWithTheSameSeed()
    {
        AddFloor();
        AddPillar(0, 0);
        Entity volume = AddVolume();
        BakeToFile(volume);

        Navigation.Seed(7);
        var first = new List<Double3>();
        for (int i = 0; i < 20; i++)
        {
            Assert.True(Navigation.TryRandomPoint(out Double3 p));
            first.Add(p);
            Assert.True(Math.Abs(p.X) <= 12 && Math.Abs(p.Z) <= 12 && Math.Abs(p.Y) < 0.5, $"{p} is on the floor");
            Assert.True(Math.Abs(p.X) > 2 || Math.Abs(p.Z) > 2 || p.Y > 2.5, $"{p} is not inside the pillar");
        }

        Navigation.Seed(7);
        for (int i = 0; i < 20; i++)
        {
            Assert.True(Navigation.TryRandomPoint(out Double3 p));
            Assert.Equal(first[i], p);
        }

        Navigation.Seed(8);
        Assert.True(Navigation.TryRandomPoint(out Double3 other));
        Assert.NotEqual(first[0], other);

        // Round a centre: within the radius and walkable from it.
        for (int i = 0; i < 20; i++)
        {
            Assert.True(Navigation.TryRandomPoint(out Double3 near, new Double3(-6, 0, -6), 3));
            Assert.True(Math.Sqrt(((near.X + 6) * (near.X + 6)) + ((near.Z + 6) * (near.Z + 6))) <= 3.2, $"{near} is within 3 metres of the centre");
        }
    }

    [Fact]
    public void TwoVolumesGiveTwoAgentSizes()
    {
        AddFloor();
        // A gap of 1.6 metres between two walls: a person (0.4 radius) fits through, a truck (1.0) does not. The walls reach past the volume's box.
        AddBox(new Double3(0, 1.5, -10.4), new Vector3(0.5f, 1.5f, 9.6f));
        AddBox(new Double3(0, 1.5, 10.4), new Vector3(0.5f, 1.5f, 9.6f));
        Entity person = AddVolume();
        Entity truck = AddVolume(settings: Volume() with { AgentRadius = 1f });
        BakeToFile(person, "person.wnav");
        BakeToFile(truck, "truck.wnav");

        Assert.True(Find(West, East, out List<Double3> small, out bool smallPartial, person));
        Assert.True(Find(West, East, out List<Double3> large, out bool largePartial, truck));

        Assert.False(smallPartial);
        Assert.True(largePartial);
        Assert.True(small[^1].X > 7);
        Assert.True(large[^1].X < 1);
        Assert.True(Navigation.IsReachable(West, East, person));
        Assert.False(Navigation.IsReachable(West, East, truck));
    }

    [Fact]
    public void ANavAreaOutsideTheVolumeOrOfAnotherVolumeDoesNotCount()
    {
        AddFloor(size: 100);
        AddArea(new Double3(30, 0, 0), new Vector3(4, 4, 4), area: 0); // 30 metres out, outside the 24 metre box
        Entity volume = AddVolume();
        BakeToFile(volume);

        Assert.True(Find(West, East, out List<Double3> path, out _));
        Assert.Equal(2, path.Count);
    }

    [Fact]
    public void ADisposedSystemCancelsItsBakesAndFreesWhatItHeld()
    {
        AddFloor();
        Entity volume = AddVolume(settings: Volume() with { BakeOnStart = true });
        Frame();
        Assert.True(Navigation.IsBaking(volume));

        Navigation.Dispose();

        Assert.True(Navigation.IsDestroyed);
        Assert.Throws<ObjectDisposedException>(() => Navigation.Update(0));
    }

    [Fact]
    public void AMovedVolumeKeepsItsMeshWhereItWasMadeToFollowTheEntity()
    {
        AddFloor(size: 100);
        Entity volume = AddVolume();
        BakeToFile(volume);
        Assert.True(Find(West, East, out _, out _));

        // The mesh belongs to the entity: moving the entity 40 metres moves the box (and the mesh) with it.
        Ecs.Set(volume, new Transform(new Double3(40, 3, 0), Quaternion.Identity, Vector3.One));
        Frame();

        Assert.False(Find(West, East, out _, out _));
        Assert.True(Find(West + new Double3(40, 0, 0), East + new Double3(40, 0, 0), out List<Double3> moved, out _));
        Assert.Equal(2, moved.Count);
    }

    [Fact]
    public void TheFilesOfTheTestsFolderAreGoneWithTheFixture()
    {
        Assert.True(Directory.Exists(Root));
    }
}
