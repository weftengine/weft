using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Core.Numerics;
using Weft.Physics;
using Weft.Reflection;
using Xunit;

namespace Weft.Navigation.Tests;

/// <summary>The same world gives the same bytes: whatever the number of tiles, threads, the order the bodies were made in, and where the volume is.</summary>
public sealed class DeterminismTests : NavigationFixture
{
    private void Level(bool reverse, double x = 0, double z = 0)
    {
        var bodies = new List<Action>
        {
            () => AddFloor(x, z),
            () => AddPillar(x - 3, z - 3, 3),
            () => AddPillar(x + 4, z + 2, 2),
            () => AddBox(new Double3(x - 4, 0.25, z + 5), new Vector3(2, 0.25f, 1)),   // a low step
            () => AddBox(new Double3(x + 6, 0.5, z - 5), new Vector3(1, 0.5f, 3)),     // a wall a metre tall
        };
        if (reverse)
        {
            bodies.Reverse();
        }

        foreach (Action add in bodies)
        {
            add();
        }
    }

    [Fact]
    public void TwoBakesOfTheSameWorldGiveTheSameBytes()
    {
        Level(reverse: false);
        Entity volume = AddVolume();

        byte[] first = BakeData(volume).ToBytes();
        byte[] second = BakeData(volume).ToBytes();

        Assert.Equal(first, second);
        Assert.True(first.Length > NavMeshData.HeaderSize + 100);
    }

    [Fact]
    public void BodiesMadeInAnotherOrderGiveTheSameBytes()
    {
        Level(reverse: false);
        byte[] forward = BakeData(AddVolume()).ToBytes();
        using var other = new Reversed();

        Assert.Equal(forward, other.Bake());
    }

    private sealed class Reversed : NavigationFixture
    {
        public byte[] Bake()
        {
            AddFloor();
            AddBox(new Double3(6, 0.5, -5), new Vector3(1, 0.5f, 3));
            AddBox(new Double3(-4, 0.25, 5), new Vector3(2, 0.25f, 1));
            AddPillar(4, 2, 2);
            AddPillar(-3, -3, 3);
            return BakeData(AddVolume()).ToBytes();
        }
    }

    [Fact]
    public void BakingOnOneThreadAndOnManyGivesTheSameBytes()
    {
        Level(reverse: false);
        Entity volume = AddVolume(settings: Volume(cell: 0.2f, tile: 16)); // 6 by 6 tiles

        byte[] serial = BakeData(volume, threads: 1).ToBytes();
        byte[] parallel = BakeData(volume, threads: 6).ToBytes();

        Assert.Equal(serial, parallel);
    }

    [Fact]
    public void ManyTilesGiveTheSamePathAsOneBigTile()
    {
        Level(reverse: false);
        Entity small = AddVolume(settings: Volume(tile: 16)); // 5 by 5 tiles of 4 metres
        Entity big = AddVolume(settings: Volume(tile: 255)); // one tile
        BakeToFile(small, "small.wnav");
        BakeToFile(big, "big.wnav");

        Double3 from = new(-9, 0, -8);
        Double3 to = new(9, 0, 8);
        Assert.True(Find(from, to, out List<Double3> tiled, out _, small));
        Assert.True(Find(from, to, out List<Double3> single, out _, big));

        Assert.InRange(LengthOf(tiled), LengthOf(single) - 0.6, LengthOf(single) + 0.6);
        Assert.True(Navigation.IsReachable(from, to, small));
        Assert.True(Navigation.IsReachable(from, to, big));
    }

    [Fact]
    public void AVolumeAMillionMetresFromTheOriginGivesTheMeshAndPathOfOneAtTheOrigin()
    {
        const double Far = 1_000_000;
        Level(reverse: false);
        Entity near = AddVolume();
        NavMeshData nearData = BakeData(near);
        byte[] nearBytes = nearData.ToBytes();
        BakeToFile(near, "near.wnav");
        Assert.True(Find(new Double3(-9, 0, -8), new Double3(9, 0, 8), out List<Double3> expected, out _, near));

        using var far = new Far(Far);
        (byte[] farBytes, List<Double3> actual) = far.Bake();

        // The mesh is relative to the volume's centre, so it is the same bytes but the centre in the header.
        Assert.Equal(nearBytes.AsSpan(NavMeshData.HeaderSize).ToArray(), farBytes.AsSpan(NavMeshData.HeaderSize).ToArray());
        Assert.Equal(expected.Count, actual.Count);
        for (int i = 0; i < expected.Count; i++)
        {
            Assert.Equal(expected[i].X + Far, actual[i].X, 1e-3);
            Assert.Equal(expected[i].Y, actual[i].Y, 1e-3);
            Assert.Equal(expected[i].Z + Far, actual[i].Z, 1e-3);
        }
    }

    private sealed class Far(double offset) : NavigationFixture
    {
        public (byte[], List<Double3>) Bake()
        {
            AddFloor(offset, offset);
            AddPillar(offset - 3, offset - 3, 3);
            AddPillar(offset + 4, offset + 2, 2);
            AddBox(new Double3(offset - 4, 0.25, offset + 5), new Vector3(2, 0.25f, 1));
            AddBox(new Double3(offset + 6, 0.5, offset - 5), new Vector3(1, 0.5f, 3));
            Entity volume = AddVolume(offset, offset);
            byte[] bytes = BakeData(volume).ToBytes();
            BakeToFile(volume, "far.wnav");
            Assert.True(Find(new Double3(offset - 9, 0, offset - 8), new Double3(offset + 9, 0, offset + 8), out List<Double3> path, out _));
            return (bytes, path);
        }
    }
}
