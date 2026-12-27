using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Weft.Content.FileSystem;
using Weft.Content.Terrain;
using Weft.Core.Assets;
using Xunit;

namespace Weft.Content.Tests;

/// <summary><see cref="TerrainData"/>: heights, normals, holes, layer weights, the min/max tree, rays and edits.</summary>
public sealed class TerrainDataTests
{
    private const int Samples = 257;

    private static TerrainAsset Asset(int samples = Samples, float size = 256f, params string[] materials) => new()
    {
        Uid = AssetUid.New(),
        Size = size,
        Samples = samples,
        MinHeight = -32f,
        MaxHeight = 96f,
        HeightsFile = "t.heights.png",
        SplatFiles = materials.Length > 4 ? ["t.splat.png", "t.splat2.png"] : materials.Length > 0 ? ["t.splat.png"] : [],
        Layers = [.. materials.Select(m => new TerrainLayer(AssetRef.FromPath("res://" + m + ".wmat"), 4f))],
    };

    // Rolling hills made of a few sines: smooth enough to be a landscape, steep enough that rays meet it at every angle.
    private static ushort[] Hills(TerrainAsset asset, int seed = 1)
    {
        var random = new Random(seed);
        float a = random.NextSingle() * 6f;
        float b = random.NextSingle() * 6f;
        ushort[] heights = new ushort[asset.Samples * asset.Samples];
        for (int z = 0; z < asset.Samples; z++)
        {
            for (int x = 0; x < asset.Samples; x++)
            {
                float u = (float)x / (asset.Samples - 1);
                float v = (float)z / (asset.Samples - 1);
                float metres = 30f + (22f * MathF.Sin((u * 9f) + a)) + (18f * MathF.Cos((v * 7f) + b)) + (8f * MathF.Sin((u + v) * 31f));
                heights[(z * asset.Samples) + x] = TerrainData.ToRaw(asset, metres);
            }
        }

        return heights;
    }

    private static TerrainMap Map(int width, int height, int channels, Func<int, int, int, byte> pixel)
    {
        byte[] pixels = new byte[width * height * channels];
        for (int z = 0; z < height; z++)
        {
            for (int x = 0; x < width; x++)
            {
                for (int c = 0; c < channels; c++)
                {
                    pixels[(((z * width) + x) * channels) + c] = pixel(x, z, c);
                }
            }
        }

        return new TerrainMap(width, height, channels, pixels);
    }

    // ---- Heights and normals ----

    [Fact]
    public void AFlatTerrainIsFlatEverywhere()
    {
        TerrainData data = TerrainData.Flat(Asset(), 12.5f);

        foreach ((float x, float z) in new[] { (0f, 0f), (256f, 256f), (100.3f, 17.9f), (-5f, 400f) })
        {
            Assert.Equal(12.5f, data.HeightAt(x, z), 0.002f);
            Assert.Equal(Vector3.UnitY, data.NormalAt(x, z));
        }
    }

    [Fact]
    public void ARampHasTheHeightAndTheNormalOfItsSlope()
    {
        // 0.25 m of rise for each metre along x: samples are 1 m apart on a 257-sample, 256 m terrain.
        TerrainAsset asset = Asset();
        ushort[] heights = new ushort[Samples * Samples];
        for (int z = 0; z < Samples; z++)
        {
            for (int x = 0; x < Samples; x++)
            {
                heights[(z * Samples) + x] = TerrainData.ToRaw(asset, -30f + (0.25f * x));
            }
        }

        var data = new TerrainData(asset, heights);

        Assert.Equal(-30f, data.HeightAt(0f, 3f), 0.005f);
        Assert.Equal(-30f + 25f, data.HeightAt(100f, 7f), 0.005f);
        Assert.Equal(-30f + 25.125f, data.HeightAt(100.5f, 200f), 0.005f);   // between two samples: halfway
        Assert.Equal(-30f + 64f, data.HeightAt(256f, 256f), 0.005f);
        Vector3 expected = Vector3.Normalize(new Vector3(-0.25f, 1f, 0f));
        Assert.Equal(expected.X, data.NormalAt(60.2f, 30f).X, 0.01f);
        Assert.Equal(expected.Y, data.NormalAt(60.2f, 30f).Y, 0.01f);
        Assert.Equal(0f, data.NormalAt(60.2f, 30f).Z, 0.01f);
    }

    [Fact]
    public void HeightAtIsBilinearBetweenTheFourSamples()
    {
        TerrainAsset asset = Asset();
        ushort[] heights = new ushort[Samples * Samples];
        heights[(10 * Samples) + 10] = TerrainData.ToRaw(asset, 0f);
        heights[(10 * Samples) + 11] = TerrainData.ToRaw(asset, 8f);
        heights[(11 * Samples) + 10] = TerrainData.ToRaw(asset, 16f);
        heights[(11 * Samples) + 11] = TerrainData.ToRaw(asset, 40f);
        var data = new TerrainData(asset, heights);

        Assert.Equal(16f, data.HeightAt(10.5f, 10.5f), 0.01f);   // the mean of the four
        Assert.Equal(4f, data.HeightAt(10.5f, 10f), 0.01f);
        Assert.Equal(28f, data.HeightAt(10.5f, 11f), 0.01f);
        Assert.Equal(8f, data.HeightOfSample(11, 10), 0.002f);
    }

    [Fact]
    public void HeightAtOutsideTheTerrainIsTheNearestEdge()
    {
        TerrainAsset asset = Asset();
        var data = new TerrainData(asset, Hills(asset));

        Assert.Equal(data.HeightAt(0f, 100f), data.HeightAt(-50f, 100f));
        Assert.Equal(data.HeightAt(256f, 100f), data.HeightAt(999f, 100f));
        Assert.Equal(data.HeightAt(100f, 0f), data.HeightAt(100f, -1f));
        Assert.True(float.IsFinite(data.HeightAt(float.NaN, float.NaN)));
    }

    [Fact]
    public void ANormalIsAUnitVectorThatPointsUp()
    {
        TerrainAsset asset = Asset();
        var data = new TerrainData(asset, Hills(asset, 4));
        var random = new Random(8);
        for (int i = 0; i < 500; i++)
        {
            Vector3 n = data.NormalAt(random.NextSingle() * 256f, random.NextSingle() * 256f);
            Assert.Equal(1f, n.Length(), 1e-4f);
            Assert.True(n.Y > 0f);
        }
    }

    [Fact]
    public void ASmallerTerrainHasFinerCells()
    {
        TerrainAsset asset = Asset(129, 64f);
        var data = new TerrainData(asset, Hills(asset));

        Assert.Equal(0.5f, data.CellSize);
        Assert.Equal(data.HeightOfSample(128, 128), data.HeightAt(64f, 64f), 1e-4f);
    }

    [Fact]
    public void ADataWithTheWrongNumberOfHeightsIsRefused()
    {
        Assert.Throws<ArgumentException>(() => new TerrainData(Asset(), new ushort[10]));
        Assert.Throws<ArgumentException>(() => new TerrainData(Asset(), new ushort[Samples * Samples], [Map(4, 4, 3, (x, z, c) => 0)]));
    }

    // ---- The tree ----

    private static (ushort Min, ushort Max) Brute(TerrainData data, int level, int x, int z)
    {
        int quads = TerrainData.LeafQuads << level;
        ushort min = ushort.MaxValue;
        ushort max = ushort.MinValue;
        for (int sz = z * quads; sz <= (z * quads) + quads; sz++)
        {
            for (int sx = x * quads; sx <= (x * quads) + quads; sx++)
            {
                ushort h = data.Heights[(sz * data.Samples) + sx];
                min = Math.Min(min, h);
                max = Math.Max(max, h);
            }
        }

        return (min, max);
    }

    private static void AssertTreeMatches(TerrainData data)
    {
        for (int level = 0; level < data.LevelCount; level++)
        {
            int across = data.NodesAcross(level);
            for (int z = 0; z < across; z++)
            {
                for (int x = 0; x < across; x++)
                {
                    Assert.Equal(Brute(data, level, x, z), data.NodeRaw(level, x, z));
                }
            }
        }
    }

    [Theory]
    [InlineData(129, 4, 3)]
    [InlineData(257, 8, 4)]
    [InlineData(513, 16, 5)]
    public void TheTreeHasLeavesOf32QuadsAndAFewLevels(int samples, int leaves, int levels)
    {
        TerrainAsset asset = Asset(samples);
        var data = new TerrainData(asset, Hills(asset));

        Assert.Equal(leaves, data.LeavesAcross);
        Assert.Equal(levels, data.LevelCount);
        Assert.Equal(1, data.NodesAcross(levels - 1));
        Assert.Equal(leaves, data.NodesAcross(0));
        Assert.Equal(TerrainData.LeafQuads * data.CellSize, data.NodeSize(0), 1e-4f);
        AssertTreeMatches(data);
    }

    [Fact]
    public void TheRootHoldsTheLowestAndHighestSampleOfTheTerrain()
    {
        TerrainAsset asset = Asset();
        ushort[] heights = Hills(asset, 6);
        var data = new TerrainData(asset, heights);

        Assert.Equal((heights.Min(), heights.Max()), data.NodeRaw(data.LevelCount - 1, 0, 0));
        data.NodeBounds(data.LevelCount - 1, 0, 0, out Vector3 min, out Vector3 max);
        Assert.Equal(0f, min.X);
        Assert.Equal(256f, max.X, 1e-3f);
        Assert.Equal(256f, max.Z, 1e-3f);
        Assert.Equal(data.ToMetres(heights.Min()), min.Y, 1e-4f);
        Assert.Equal(data.ToMetres(heights.Max()), max.Y, 1e-4f);
    }

    [Fact]
    public void EditsKeepTheTreeRightIncludingBorderSamplesSharedByTwoLeaves()
    {
        TerrainAsset asset = Asset();
        var data = new TerrainData(asset, Hills(asset, 3));
        var random = new Random(11);

        for (int i = 0; i < 40; i++)
        {
            int x = random.Next(Samples);
            int z = random.Next(Samples);
            int w = random.Next(0, Math.Min(40, Samples - x) + 1);
            int h = random.Next(0, Math.Min(40, Samples - z) + 1);
            ushort[] values = new ushort[w * h];
            for (int k = 0; k < values.Length; k++)
            {
                values[k] = (ushort)random.Next(0x10000);
            }

            data.SetHeights(new TerrainRect(x, z, w, h), values);
            AssertTreeMatches(data);
        }

        // Exactly on the border samples of the leaves.
        data.SetHeights(new TerrainRect(32, 32, 1, 1), [65535]);
        data.SetHeights(new TerrainRect(64, 0, 1, 1), [0]);
        data.SetHeights(new TerrainRect(Samples - 1, Samples - 1, 1, 1), [123]);
        AssertTreeMatches(data);
        Assert.Equal(65535, data.NodeRaw(0, 0, 0).Max);
        Assert.Equal(65535, data.NodeRaw(0, 1, 1).Max);
    }

    [Fact]
    public void AnEditGrowsTheDirtyRectangleAndCountsARevision()
    {
        TerrainAsset asset = Asset();
        var data = new TerrainData(asset, Hills(asset));

        Assert.True(data.DirtyHeights.IsEmpty);
        int revision = data.Revision;
        data.SetHeights(new TerrainRect(10, 20, 2, 2), [1, 2, 3, 4]);
        data.SetHeights(new TerrainRect(50, 5, 1, 3), [5, 6, 7]);

        Assert.Equal(new TerrainRect(10, 5, 41, 17), data.DirtyHeights);
        Assert.Equal(revision + 2, data.Revision);
        Assert.True(data.IsModified);
        Assert.Equal(new TerrainRect(10, 5, 41, 17), data.TakeDirtyHeights());
        Assert.True(data.DirtyHeights.IsEmpty);
        Assert.Equal(3, data.Heights[(21 * Samples) + 10]);
        ushort[] back = new ushort[4];
        data.GetHeights(new TerrainRect(10, 20, 2, 2), back);
        Assert.Equal([1, 2, 3, 4], back);
    }

    [Fact]
    public void EachMapCountsItsOwnRevisions()
    {
        TerrainAsset asset = new() { Size = 256f, Samples = Samples, HeightsFile = "t.heights.png", SplatFiles = ["t.splat.png"], HolesFile = "t.holes.png", Layers = [new TerrainLayer(AssetRef.FromPath("res://a.wmat"), 4f)] };
        var data = new TerrainData(asset, Hills(asset), [new TerrainMap(16, 16, 4, new byte[16 * 16 * 4])], new TerrainMap(16, 16, 1, new byte[16 * 16]));
        Assert.Equal(0, data.HeightsRevision);
        Assert.Equal(0, data.SplatRevision);
        Assert.Equal(0, data.HolesRevision);

        data.SetHeights(new TerrainRect(1, 1, 1, 1), [9]);
        Assert.Equal((1, 0, 0), (data.HeightsRevision, data.SplatRevision, data.HolesRevision));
        data.SetSplat(0, new TerrainRect(0, 0, 1, 1), [1, 2, 3, 4]);
        Assert.Equal((1, 1, 0), (data.HeightsRevision, data.SplatRevision, data.HolesRevision));
        data.SetHoles(new TerrainRect(0, 0, 1, 1), [255]);
        Assert.Equal((1, 1, 1), (data.HeightsRevision, data.SplatRevision, data.HolesRevision));
        Assert.Equal(3, data.Revision);
    }

    [Fact]
    public void EveryCopyOnTheGpuCanAskWhatChangedSinceItsRevisionWithoutEmptyingAnything()
    {
        TerrainAsset asset = Asset();
        var data = new TerrainData(asset, Hills(asset));
        Assert.Equal(TerrainRect.Empty, data.HeightsChangedSince(0));

        data.SetHeights(new TerrainRect(10, 20, 2, 2), [1, 2, 3, 4]);   // revision 1
        data.SetHeights(new TerrainRect(50, 5, 1, 3), [5, 6, 7]);        // revision 2
        data.SetHeights(new TerrainRect(0, 0, 4, 1), [1, 1, 1, 1]);      // revision 3

        // A copy made at revision 0 needs all three, one made at 1 the last two, one made at 2 the last, one at 3 nothing.
        Assert.Equal(new TerrainRect(0, 0, 51, 22), data.HeightsChangedSince(0));
        Assert.Equal(new TerrainRect(0, 0, 51, 8), data.HeightsChangedSince(1));
        Assert.Equal(new TerrainRect(0, 0, 4, 1), data.HeightsChangedSince(2));
        Assert.Equal(TerrainRect.Empty, data.HeightsChangedSince(3));

        // Asking does not take the rectangle away: another copy gets the same answer, and the saver's dirty rectangle is the editor's own.
        Assert.Equal(new TerrainRect(0, 0, 51, 22), data.HeightsChangedSince(0));
        Assert.False(data.DirtyHeights.IsEmpty);

        // A revision that is not this ground's is not known.
        Assert.Null(data.HeightsChangedSince(4));
        Assert.Null(data.HeightsChangedSince(-1));
    }

    [Fact]
    public void WhenTheEditsAreMoreThanTheLogRemembersACopyIsToldItIsNotKnown()
    {
        TerrainAsset asset = Asset();
        var data = new TerrainData(asset, Hills(asset));
        for (int i = 0; i < 300; i++)
        {
            data.SetHeights(new TerrainRect(i % 200, 0, 1, 1), [7]);
        }

        Assert.Null(data.HeightsChangedSince(0));
        Assert.Null(data.HeightsChangedSince(30));
        TerrainRect recent = data.HeightsChangedSince(250)!.Value;
        Assert.Equal(new TerrainRect(50, 0, 50, 1), recent);   // edits 251 to 300 are at x = 50 to 99
    }

    [Fact]
    public void AnEditOutsideTheMapOrOfTheWrongSizeIsRefused()
    {
        TerrainAsset asset = Asset();
        var data = new TerrainData(asset, Hills(asset));

        Assert.Throws<ArgumentOutOfRangeException>(() => data.SetHeights(new TerrainRect(250, 0, 8, 1), new ushort[8]));
        Assert.Throws<ArgumentOutOfRangeException>(() => data.SetHeights(new TerrainRect(-1, 0, 1, 1), new ushort[1]));
        Assert.Throws<ArgumentException>(() => data.SetHeights(new TerrainRect(0, 0, 2, 2), new ushort[3]));
        Assert.Equal(0, data.Revision);
    }

    // ---- Rays ----

    private static bool BruteRay(TerrainData data, Vector3 origin, Vector3 direction, float maxDistance, out float distance)
    {
        Vector3 dir = Vector3.Normalize(direction);
        float best = maxDistance;
        bool found = false;
        for (int z = 0; z < data.Samples - 1; z++)
        {
            for (int x = 0; x < data.Samples - 1; x++)
            {
                if (data.IsHoleSample(x, z) || data.IsHoleSample(x + 1, z + 1))
                {
                    continue;
                }

                Vector3 v00 = Vertex(data, x, z);
                Vector3 v01 = Vertex(data, x, z + 1);
                Vector3 v10 = Vertex(data, x + 1, z);
                Vector3 v11 = Vertex(data, x + 1, z + 1);
                if (!data.IsHoleSample(x, z + 1) && Moller(origin, dir, v00, v01, v11, out float t0) && t0 < best)
                {
                    best = t0;
                    found = true;
                }

                if (!data.IsHoleSample(x + 1, z) && Moller(origin, dir, v00, v11, v10, out float t1) && t1 < best)
                {
                    best = t1;
                    found = true;
                }
            }
        }

        distance = best;
        return found;
    }

    private static Vector3 Vertex(TerrainData data, int x, int z) => new(x * data.CellSize, data.HeightOfSample(x, z), z * data.CellSize);

    private static bool Moller(Vector3 o, Vector3 d, Vector3 a, Vector3 b, Vector3 c, out float t)
    {
        t = 0;
        Vector3 e1 = b - a;
        Vector3 e2 = c - a;
        Vector3 p = Vector3.Cross(d, e2);
        float det = Vector3.Dot(e1, p);
        if (MathF.Abs(det) < 1e-9f)
        {
            return false;
        }

        float inv = 1f / det;
        Vector3 s = o - a;
        float u = Vector3.Dot(s, p) * inv;
        if (u < 0f || u > 1f)
        {
            return false;
        }

        Vector3 q = Vector3.Cross(s, e1);
        float v = Vector3.Dot(d, q) * inv;
        if (v < 0f || u + v > 1f)
        {
            return false;
        }

        t = Vector3.Dot(e2, q) * inv;
        return t > 0f;
    }

    private static void CompareRays(TerrainData data, int count, int seed)
    {
        var random = new Random(seed);
        int hits = 0;
        for (int i = 0; i < count; i++)
        {
            float extent = data.Size * 1.3f;
            float margin = data.Size * 0.15f;
            var origin = new Vector3((random.NextSingle() * extent) - margin, (random.NextSingle() * 160f) - 40f, (random.NextSingle() * extent) - margin);
            Vector3 direction;
            do
            {
                direction = new Vector3(random.NextSingle() - 0.5f, random.NextSingle() - 0.5f, random.NextSingle() - 0.5f);
            }
            while (direction.LengthSquared() < 0.01f);

            float max = 20f + (random.NextSingle() * data.Size * 1.5f);
            bool expected = BruteRay(data, origin, direction, max, out float distance);
            bool found = data.Raycast(origin, direction, max, out TerrainHit hit);

            Assert.True(expected == found, $"ray {i}: origin {origin} direction {direction} max {max}: tree {found}, brute force {expected}");
            if (found)
            {
                hits++;
                Assert.Equal(distance, hit.Distance, 1e-2f);
                Assert.Equal(1f, hit.Normal.Length(), 1e-3f);
                Assert.True(hit.Normal.Y > 0f);
                Vector3 on = origin + (Vector3.Normalize(direction) * hit.Distance);
                Assert.Equal(on.X, hit.Position.X, 1e-2f);
                Assert.Equal(on.Y, hit.Position.Y, 1e-2f);
                Assert.Equal(on.Z, hit.Position.Z, 1e-2f);
            }
        }

        Assert.True(hits > count / 10, $"only {hits} of {count} rays hit: the test is not looking at anything");
    }

    [Fact]
    public void RaysMeetTheSameGroundAsABruteForceOverEveryTriangle()
    {
        TerrainAsset asset = Asset();
        CompareRays(new TerrainData(asset, Hills(asset, 2)), 100, 21);
    }

    [Fact]
    public void RaysAgreeOnASmallTerrainWithHolesToo()
    {
        TerrainAsset asset = Asset(129, 64f);
        TerrainMap holes = Map(64, 64, 1, (x, z, _) => (byte)((x / 8 + z / 8) % 3 == 0 ? 0 : 255));
        var data = new TerrainData(asset, Hills(asset, 5), null, holes);

        CompareRays(data, 400, 33);
    }

    [Fact]
    public void RaysAfterEditsStillAgree()
    {
        TerrainAsset asset = Asset();
        var data = new TerrainData(asset, Hills(asset, 9));
        data.SetHeights(new TerrainRect(60, 60, 30, 30), Enumerable.Repeat((ushort)60000, 900).ToArray());
        data.SetHeights(new TerrainRect(0, 200, 50, 20), Enumerable.Repeat((ushort)0, 1000).ToArray());

        CompareRays(data, 100, 77);
    }

    [Fact]
    public void ARayFromAboveHitsFlatGroundAtTheRightPlaceAndNormal()
    {
        var data = TerrainData.Flat(Asset(), 10f);

        Assert.True(data.Raycast(new Vector3(100f, 50f, 100f), -Vector3.UnitY, 100f, out TerrainHit hit));
        Assert.Equal(40f, hit.Distance, 0.01f);
        Assert.Equal(10f, hit.Position.Y, 0.01f);
        Assert.Equal(Vector3.UnitY, hit.Normal);
        Assert.Equal((100, 100), (hit.CellX, hit.CellZ));
        Assert.False(data.Raycast(new Vector3(100f, 50f, 100f), -Vector3.UnitY, 30f, out _));   // not far enough
        Assert.False(data.Raycast(new Vector3(100f, 50f, 100f), Vector3.UnitY, 100f, out _));   // away from it
        Assert.False(data.Raycast(new Vector3(500f, 50f, 100f), -Vector3.UnitY, 100f, out _));  // beside it
        Assert.True(data.Raycast(new Vector3(100f, -20f, 100f), Vector3.UnitY, 100f, out TerrainHit below));   // from under the ground
        Assert.Equal(30f, below.Distance, 0.01f);
    }

    [Fact]
    public void ARayOfNoLengthOrANonNumberMeetsNothing()
    {
        var data = TerrainData.Flat(Asset(), 10f);

        Assert.False(data.Raycast(new Vector3(1f, 50f, 1f), Vector3.Zero, 100f, out _));
        Assert.False(data.Raycast(new Vector3(float.NaN, 50f, 1f), -Vector3.UnitY, 100f, out _));
        Assert.False(data.Raycast(new Vector3(1f, 50f, 1f), -Vector3.UnitY, 0f, out _));
        Assert.False(data.Raycast(new Vector3(1f, 50f, 1f), -Vector3.UnitY, float.NaN, out _));
    }

    [Fact]
    public void ARayGoesThroughAHoleAndHitsTheGroundBeyond()
    {
        TerrainAsset asset = Asset(129, 64f);
        TerrainMap holes = Map(64, 64, 1, (x, z, _) => (byte)(x is >= 28 and < 36 && z is >= 28 and < 36 ? 0 : 255));
        var data = new TerrainData(asset, new ushort[129 * 129], null, holes);

        Assert.False(data.Raycast(new Vector3(32f, 50f, 32f), -Vector3.UnitY, 100f, out _));   // straight down through the hole
        Assert.True(data.Raycast(new Vector3(10f, 50f, 10f), -Vector3.UnitY, 100f, out _));
        Assert.True(data.IsHole(32f, 32f));
        Assert.False(data.IsHole(10f, 10f));
    }

    // ---- Holes, layers ----

    [Fact]
    public void ATerrainWithoutAMapOfHolesHasNone()
    {
        var data = TerrainData.Flat(Asset());

        Assert.False(data.IsHole(10f, 10f));
        Assert.False(data.IsHoleSample(3, 3));
        Assert.Throws<InvalidOperationException>(() => data.SetHoles(new TerrainRect(0, 0, 1, 1), [0]));
    }

    [Fact]
    public void AnEditedMapOfHolesMakesAHoleAndAFilledOneRemovesIt()
    {
        TerrainAsset asset = Asset();
        var data = new TerrainData(asset, new ushort[Samples * Samples], null, Map(128, 128, 1, (_, _, _) => 255));

        Assert.False(data.IsHole(20f, 20f));
        data.SetHoles(new TerrainRect(9, 9, 2, 2), [0, 0, 0, 0]);   // pixels 9..10 of 128 over 256 m: 18 to 22 m
        Assert.True(data.IsHole(20f, 20f));
        Assert.False(data.IsHole(30f, 30f));
        data.SetHoles(new TerrainRect(9, 9, 2, 2), [255, 255, 255, 255]);
        Assert.False(data.IsHole(20f, 20f));
    }

    [Fact]
    public void WithoutASplatMapTheFirstLayerHasAllTheWeight()
    {
        var data = new TerrainData(Asset(Samples, 256f, "grass", "rock"), new ushort[Samples * Samples]);

        Assert.Equal([1f, 0, 0, 0, 0, 0, 0, 0], data.Weights(10f, 10f));
        Assert.Equal((0, 1f), data.LayerAt(10f, 10f));
    }

    [Fact]
    public void WeightsAreNormalizedAndLayersTheTerrainLacksAreDropped()
    {
        // Two layers; the map says 200, 100, 50, 25 for layers 0 to 3 everywhere: layers 2 and 3 do not exist, so they are dropped.
        TerrainAsset asset = Asset(Samples, 256f, "a", "b");
        TerrainMap splat = Map(16, 16, 4, (_, _, c) => (byte)(200 >> c));
        var data = new TerrainData(asset, new ushort[Samples * Samples], [splat]);

        float[] weights = data.Weights(100f, 100f);

        Assert.Equal(8, weights.Length);
        Assert.Equal(1f, weights.Sum(), 1e-5f);
        Assert.Equal(2f / 3f, weights[0], 1e-4f);
        Assert.Equal(1f / 3f, weights[1], 1e-4f);
        Assert.All(weights.Skip(2), w => Assert.Equal(0f, w));
        Assert.Equal(0, data.LayerAt(100f, 100f).Layer);
        Assert.Equal(2f / 3f, data.LayerAt(100f, 100f).Weight, 1e-4f);
    }

    [Fact]
    public void ASecondSplatMapHoldsLayersFourToSeven()
    {
        string[] names = ["a", "b", "c", "d", "e", "f", "g", "h"];
        TerrainAsset asset = Asset(Samples, 256f, names);
        TerrainMap first = Map(4, 4, 4, (_, _, _) => 0);
        TerrainMap second = Map(4, 4, 4, (_, _, c) => (byte)(c == 2 ? 255 : 0));
        var data = new TerrainData(asset, new ushort[Samples * Samples], [first, second]);

        Assert.Equal((6, 1f), data.LayerAt(50f, 50f));
        Assert.Equal(1f, data.Weights(50f, 50f)[6]);
    }

    [Fact]
    public void AMapIsStretchedOverTheTerrainAndBlendedBetweenPixels()
    {
        // Left half layer 0, right half layer 1, on a 2-pixel-wide map: the weights cross over in the middle.
        TerrainAsset asset = Asset(Samples, 256f, "a", "b");
        TerrainMap splat = Map(2, 1, 4, (x, _, c) => (byte)(c == x ? 255 : 0));
        var data = new TerrainData(asset, new ushort[Samples * Samples], [splat]);

        Assert.Equal((0, 1f), data.LayerAt(10f, 5f));
        Assert.Equal((1, 1f), data.LayerAt(250f, 5f));
        float[] middle = data.Weights(128f, 5f);
        Assert.Equal(0.5f, middle[0], 0.02f);
        Assert.Equal(0.5f, middle[1], 0.02f);
        Assert.Equal((0, 0.5f), (data.LayerAt(128f, 5f).Layer, MathF.Round(data.LayerAt(128f, 5f).Weight, 1)));
    }

    [Fact]
    public void WeightsNeedEightPlaces()
    {
        var data = TerrainData.Flat(Asset());

        Assert.Throws<ArgumentException>(() => data.Weights(1f, 1f, new float[4]));
    }

    [Fact]
    public void ASplatEditChangesWhatTheGroundIs()
    {
        TerrainAsset asset = Asset(Samples, 256f, "a", "b");
        var data = new TerrainData(asset, new ushort[Samples * Samples], [Map(8, 8, 4, (_, _, c) => (byte)(c == 0 ? 255 : 0))]);

        Assert.Equal(0, data.LayerAt(200f, 200f).Layer);
        data.SetSplat(0, new TerrainRect(5, 5, 3, 3), Enumerable.Repeat<byte>(0, 36).Select((_, i) => (byte)(i % 4 == 1 ? 255 : 0)).ToArray());
        Assert.Equal(1, data.LayerAt(240f, 240f).Layer);
        Assert.Throws<ArgumentOutOfRangeException>(() => data.SetSplat(1, new TerrainRect(0, 0, 1, 1), new byte[4]));
    }

    // ---- Files ----

    private sealed class Folder : IDisposable
    {
        private readonly TempFolder _folder = new();

        public Folder()
        {
            Files = new VirtualFileSystem();
            Files.Mount("res://", new DirectorySource(_folder.Root, writable: true));
        }

        public VirtualFileSystem Files { get; }

        public string Full(string relative) => Path.Combine(_folder.Root, relative);

        public void Dispose() => _folder.Dispose();
    }

    [Fact]
    public void AMakeSaveAndLoadRoundTripsEveryMap()
    {
        using var folder = new Folder();
        TerrainAsset asset = new()
        {
            Uid = AssetUid.New(),
            HeightsFile = "maps/t.heights.png",
            SplatFiles = ["maps/t.splat.png"],
            HolesFile = "maps/t.holes.png",
            Layers = [new TerrainLayer(AssetRef.FromPath("res://a.wmat"), 2f), new TerrainLayer(AssetRef.FromPath("res://b.wmat"), 2f)],
        };
        var data = new TerrainData(asset, Hills(asset, 12), [Map(32, 32, 4, (x, z, c) => (byte)((x * 8) + (z * 3) + c))], Map(64, 64, 1, (x, z, _) => (byte)((x + z) % 5 == 0 ? 0 : 255)));
        data.SetHeights(new TerrainRect(0, 0, 1, 1), [1234]);   // marks the heights as changed
        data.SetSplat(0, new TerrainRect(0, 0, 1, 1), [9, 8, 7, 6]);
        data.SetHoles(new TerrainRect(0, 0, 1, 1), [0]);

        IReadOnlyList<string> written = data.Save(folder.Files, "res://levels/t.wter");

        Assert.Equal(["res://levels/maps/t.heights.png", "res://levels/maps/t.splat.png", "res://levels/maps/t.holes.png"], written);
        Assert.False(data.IsModified);
        TerrainData loaded = TerrainData.Load(folder.Files, "res://levels/t.wter", asset);
        Assert.Equal(data.Heights.ToArray(), loaded.Heights.ToArray());
        Assert.Equal(data.Splats[0].Pixels, loaded.Splats[0].Pixels);
        Assert.Equal(data.Holes!.Pixels, loaded.Holes!.Pixels);
        Assert.Equal(1234, loaded.Heights[0]);
    }

    [Fact]
    public void SavingWritesOnlyWhatChanged()
    {
        using var folder = new Folder();
        TerrainAsset asset = new() { Uid = AssetUid.New(), HeightsFile = "t.heights.png", SplatFiles = ["t.splat.png"] };
        var data = new TerrainData(asset, Hills(asset), [Map(8, 8, 4, (_, _, _) => 0)]);

        Assert.Empty(data.Save(folder.Files, "res://t.wter"));
        Assert.False(File.Exists(folder.Full("t.heights.png")));
        data.SetSplat(0, new TerrainRect(0, 0, 1, 1), [1, 2, 3, 4]);
        Assert.Equal(["res://t.splat.png"], data.Save(folder.Files, "res://t.wter"));
        Assert.False(File.Exists(folder.Full("t.heights.png")));
        Assert.Empty(data.Save(folder.Files, "res://t.wter"));
    }

    [Fact]
    public void ALoadedTerrainFromTheDocumentAndItsFlatStarterMapHasFlatGround()
    {
        using var folder = new Folder();
        TerrainAsset asset = TerrainAsset.Starter(AssetUid.New(), "new");
        folder.Files.WriteAllText("res://new.wter", asset.ToXml());
        folder.Files.WriteAllBytes("res://new.heights.png", Png16.Encode(asset.Samples, asset.Samples, TerrainData.Flat(asset, 0f).Heights));

        TerrainData data = TerrainData.Load(folder.Files, "res://new.wter");

        Assert.Equal(0f, data.HeightAt(100f, 100f), 0.002f);
        Assert.Equal(Vector3.UnitY, data.NormalAt(100f, 100f));
    }

    [Fact]
    public void AnEightBitHeightmapIsAcceptedAndSpreadOverTheRange()
    {
        using var folder = new Folder();
        TerrainAsset asset = new() { Uid = AssetUid.New(), HeightsFile = "t.heights.png", Samples = 129, Size = 128f };
        byte[] grey = new byte[129 * 129];
        Array.Fill(grey, (byte)255);
        folder.Files.WriteAllBytes("res://t.heights.png", Png.EncodeGrey(129, 129, grey));

        TerrainData data = TerrainData.Load(folder.Files, "res://t.wter", asset);

        Assert.Equal(asset.MaxHeight, data.HeightAt(50f, 50f), 0.01f);
    }

    [Fact]
    public void AMissingOrWrongSizedMapIsRefusedWithItsName()
    {
        using var folder = new Folder();
        TerrainAsset asset = TerrainAsset.Starter(AssetUid.New(), "a");

        ContentException missing = Assert.Throws<ContentException>(() => TerrainData.Load(folder.Files, "res://a.wter", asset));
        Assert.Contains("a.heights.png", missing.Message, StringComparison.Ordinal);

        folder.Files.WriteAllBytes("res://a.heights.png", Png16.Encode(129, 129, new ushort[129 * 129]));
        ContentException size = Assert.Throws<ContentException>(() => TerrainData.Load(folder.Files, "res://a.wter", asset));
        Assert.Contains("a.heights.png", size.Message, StringComparison.Ordinal);
        Assert.Contains("129", size.Message, StringComparison.Ordinal);

        folder.Files.WriteAllBytes("res://a.heights.png", [1, 2, 3, 4]);
        Assert.ThrowsAny<ContentException>(() => TerrainData.Load(folder.Files, "res://a.wter", asset));
    }

    // A small PNG that says in its header that it is another size: the start of what a highly compressed large one is.
    private static byte[] Claiming(byte[] png, int width, int height)
    {
        byte[] file = [.. png];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(file.AsSpan(16), width);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(file.AsSpan(20), height);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(29), Png.Update(0xFFFFFFFF, file.AsSpan(12, 17)) ^ 0xFFFFFFFF);
        return file;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AHeightmapOfTheWrongSizeIsRefusedBeforeItIsDecoded(bool sixteenBits)
    {
        using var folder = new Folder();
        TerrainAsset asset = new() { Uid = AssetUid.New(), HeightsFile = "t.heights.png", Samples = 129, Size = 128f };
        byte[] small = sixteenBits ? Png16.Encode(129, 129, new ushort[129 * 129]) : Png.EncodeGrey(129, 129, new byte[129 * 129]);
        folder.Files.WriteAllBytes("res://t.heights.png", Claiming(small, 8193, 8193));

        long before = GC.GetAllocatedBytesForCurrentThread();
        ContentException refused = Assert.Throws<ContentException>(() => TerrainData.Load(folder.Files, "res://t.wter", asset));
        Assert.Contains("is 8193x8193 pixels, but the terrain has 129x129", refused.Message, StringComparison.Ordinal);
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 1_000_000);
    }

    [Theory]
    [InlineData(false, 20_000)]
    [InlineData(true, 20_000)]
    [InlineData(false, 8194)]
    [InlineData(true, 8194)]
    public void AMapLargerThanAMapCanBeIsRefusedWithItsName(bool holes, int width)
    {
        using var folder = new Folder();
        TerrainAsset asset = new() { Uid = AssetUid.New(), HeightsFile = "t.heights.png", Samples = 129, Size = 128f, SplatFiles = holes ? [] : ["t.big.png"], HolesFile = holes ? "t.big.png" : null };
        folder.Files.WriteAllBytes("res://t.heights.png", Png16.Encode(129, 129, new ushort[129 * 129]));
        folder.Files.WriteAllBytes("res://t.big.png", Png.EncodeGrey(width, 1, new byte[width]));

        ContentException refused = Assert.Throws<ContentException>(() => TerrainData.Load(folder.Files, "res://t.wter", asset));
        Assert.Contains("t.big.png", refused.Message, StringComparison.Ordinal);
        Assert.Contains($"{width}x1", refused.Message, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => new TerrainMap(width, 1, 1, new byte[width]));
    }

    [Fact]
    public void AMapWithAPixelForEachHeightOfTheLargestGroundLoads()
    {
        using var folder = new Folder();
        TerrainAsset asset = new() { Uid = AssetUid.New(), HeightsFile = "t.heights.png", Samples = 129, Size = 128f, SplatFiles = ["t.splat.png"], HolesFile = "t.holes.png" };
        folder.Files.WriteAllBytes("res://t.heights.png", Png16.Encode(129, 129, new ushort[129 * 129]));
        folder.Files.WriteAllBytes("res://t.splat.png", Png.EncodeGrey(TerrainAsset.MaxSamples, 1, new byte[TerrainAsset.MaxSamples]));
        folder.Files.WriteAllBytes("res://t.holes.png", Png.EncodeGrey(1, TerrainAsset.MaxSamples, new byte[TerrainAsset.MaxSamples]));

        TerrainData data = TerrainData.Load(folder.Files, "res://t.wter", asset);
        Assert.Equal(TerrainAsset.MaxSamples, Assert.Single(data.Splats).Width);
        Assert.Equal(TerrainAsset.MaxSamples, data.Holes!.Height);
    }
}
