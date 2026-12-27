using System;
using System.Numerics;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Weft.Content.FileSystem;
using Weft.Content.Terrain;
using Weft.Core.Assets;
using Xunit;

namespace Weft.Content.Tests;

/// <summary>The terrain brushes on <see cref="TerrainData"/> (no editor): raise and lower, smooth, flatten, paint, holes, one undo step for a stroke, save and reload, and heightmap import.</summary>
public sealed class TerrainBrushTests
{
    private const int Samples = 257;

    private static TerrainAsset Asset(int layers = 3) => new()
    {
        Uid = AssetUid.New(),
        Size = 256f,
        Samples = Samples,
        MinHeight = 0f,
        MaxHeight = 128f,
        HeightsFile = "hills.heights.png",
        Layers = [.. Enumerable.Range(0, layers).Select(i => new TerrainLayer(AssetRef.FromPath($"res://l{i}.wmat"), 4f))],
    };

    private static TerrainData Flat(float height = 40f, int layers = 3) => TerrainData.Flat(Asset(layers), height);

    // ---- Raise, lower ----

    [Fact]
    public void RaisingChangesTheCentreByTheStrengthAndFallsToNothingAtTheRadius()
    {
        TerrainData data = Flat();
        var brush = new TerrainBrush { Mode = TerrainBrushMode.Raise, Radius = 20f, Strength = 1f, Falloff = 1f };
        float centre = data.HeightOfSample(128, 128);

        Assert.True(new TerrainStroke(data, brush).Dab(128f, 128f));

        // One dab at full strength raises the centre by 1/512 of the range (0.25 m for a range of 128 m).
        Assert.Equal(centre + 0.25f, data.HeightOfSample(128, 128), 0.004f);
        // Half way to the rim a smooth fall has a weight between 0 and 1; at the radius and beyond nothing changes.
        float half = data.HeightOfSample(138, 128) - centre;
        Assert.InRange(half, 0.05f, 0.2f);
        Assert.Equal(centre, data.HeightOfSample(148, 128), 0.002f);
        Assert.Equal(centre, data.HeightOfSample(160, 128), 0.002f);
        // The brush is round: the same distance in z gives the same change.
        Assert.Equal(half, data.HeightOfSample(128, 138) - centre, 0.004f);
    }

    [Fact]
    public void LoweringIsTheMirrorOfRaisingAndAHardBrushIsADisc()
    {
        TerrainData data = Flat();
        var brush = new TerrainBrush { Mode = TerrainBrushMode.Lower, Radius = 10f, Strength = 0.5f, Falloff = 0f };

        new TerrainStroke(data, brush).Dab(128f, 128f);

        float low = data.HeightOfSample(128, 128);
        Assert.Equal(40f - 0.125f, low, 0.004f);
        Assert.Equal(low, data.HeightOfSample(133, 128), 0.002f);   // a hard brush is as strong at 5 m as at the centre
        Assert.Equal(40f, data.HeightOfSample(139, 128), 0.002f);   // and nothing past the radius
    }

    [Fact]
    public void AScaledDabIsWorthAsManyDabs()
    {
        TerrainData a = Flat();
        TerrainData b = Flat();
        var brush = new TerrainBrush { Mode = TerrainBrushMode.Raise, Radius = 6f, Strength = 0.2f, Falloff = 0f };

        new TerrainStroke(a, brush).Dab(100f, 100f, 3f);
        var stroke = new TerrainStroke(b, brush);
        stroke.Dab(100f, 100f);
        stroke.Dab(100f, 100f);
        stroke.Dab(100f, 100f);

        Assert.Equal(a.HeightOfSample(100, 100), b.HeightOfSample(100, 100), 0.01f);
    }

    [Fact]
    public void HeightsStayInsideTheRange()
    {
        TerrainData data = Flat(127.9f);
        var stroke = new TerrainStroke(data, new TerrainBrush { Mode = TerrainBrushMode.Raise, Radius = 5f, Strength = 1f, Falloff = 0f });

        for (int i = 0; i < 5; i++)
        {
            stroke.Dab(64f, 64f);
        }

        Assert.Equal(128f, data.HeightOfSample(64, 64), 0.002f);
        Assert.Equal(ushort.MaxValue, data.Heights[(64 * Samples) + 64]);
    }

    [Fact]
    public void ADabOffTheTerrainDoesNothing()
    {
        TerrainData data = Flat();
        var stroke = new TerrainStroke(data, new TerrainBrush { Radius = 5f });

        Assert.False(stroke.Dab(-100f, 50f));
        Assert.False(stroke.Dab(float.NaN, 50f));
        Assert.Null(stroke.Finish());
        Assert.False(data.IsModified);
    }

    // ---- Smooth, flatten ----

    private static TerrainData Bumpy()
    {
        TerrainData data = Flat();
        var random = new Random(5);
        var values = new ushort[Samples * Samples];
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = (ushort)(26000 + random.Next(0, 6000));
        }

        data.SetHeights(new TerrainRect(0, 0, Samples, Samples), values);
        return data;
    }

    private static double Variance(TerrainData data, TerrainRect rect)
    {
        var values = new ushort[rect.Width * rect.Height];
        data.GetHeights(rect, values);
        double mean = values.Average(v => (double)v);
        return values.Average(v => ((double)v - mean) * ((double)v - mean));
    }

    [Fact]
    public void SmoothingReducesTheVarianceUnderTheBrushAndLeavesTheRestAlone()
    {
        TerrainData data = Bumpy();
        var inside = new TerrainRect(118, 118, 20, 20);
        var outside = new TerrainRect(10, 10, 20, 20);
        double before = Variance(data, inside);
        double outsideBefore = Variance(data, outside);

        var stroke = new TerrainStroke(data, new TerrainBrush { Mode = TerrainBrushMode.Smooth, Radius = 20f, Strength = 1f, Falloff = 0.3f });
        for (int i = 0; i < 4; i++)
        {
            stroke.Dab(128f, 128f);
        }

        Assert.True(Variance(data, inside) < before * 0.25, "smoothing should have taken most of the noise away");
        Assert.Equal(outsideBefore, Variance(data, outside));
    }

    [Fact]
    public void FlatteningGoesToTheHeightUnderTheFirstDabNotWhereTheBrushMovesTo()
    {
        TerrainData data = Flat();
        data.SetHeights(new TerrainRect(100, 100, 1, 1), [data.ToRaw(60f)]);   // a spike at (100, 100)
        data.SetHeights(new TerrainRect(120, 100, 1, 1), [data.ToRaw(10f)]);   // a pit at (120, 100)
        var stroke = new TerrainStroke(data, new TerrainBrush { Mode = TerrainBrushMode.Flatten, Radius = 30f, Strength = 1f, Falloff = 0f });

        stroke.Dab(100f, 100f);     // the ground here is 60 m high
        stroke.Dab(120f, 100f);

        Assert.Equal(60f, stroke.FlatHeight!.Value, 0.01f);
        Assert.Equal(60f, data.HeightOfSample(100, 100), 0.01f);
        Assert.Equal(60f, data.HeightOfSample(120, 100), 0.01f);
        Assert.Equal(60f, data.HeightOfSample(110, 110), 0.01f);
        Assert.Equal(40f, data.HeightOfSample(160, 100), 0.01f);   // out of reach
    }

    // ---- Paint ----

    [Fact]
    public void PaintingRaisesTheLayerAndKeepsTheWeightsAddingUpToOne()
    {
        TerrainData data = Flat();
        var stroke = new TerrainStroke(data, new TerrainBrush { Mode = TerrainBrushMode.Paint, Layer = 2, Radius = 15f, Strength = 0.4f, Falloff = 0.5f });

        for (int i = 0; i < 3; i++)
        {
            Assert.True(stroke.Dab(128f, 128f));
        }

        Assert.Single(data.Splats);   // the first stroke made the map
        Assert.True(data.IsDocumentModified);
        Assert.Equal(["hills.splat.png"], data.Asset.SplatFiles);
        Assert.Equal(2, data.LayerAt(128f, 128f).Layer);
        foreach ((float x, float z) in new[] { (128f, 128f), (133f, 128f), (140f, 135f), (120f, 120f), (10f, 10f) })
        {
            float[] weights = data.Weights(x, z);
            Assert.Equal(1f, weights.Sum(), 0.01f);
        }

        TerrainMap map = data.Splats[0];
        for (int i = 0; i < map.Width * map.Height; i++)
        {
            int sum = map.Pixels[i * 4] + map.Pixels[(i * 4) + 1] + map.Pixels[(i * 4) + 2] + map.Pixels[(i * 4) + 3];
            Assert.Equal(255, sum);
        }

        // Far from the brush, the ground is still all layer 0.
        Assert.Equal((0, 1f), data.LayerAt(10f, 10f));
    }

    [Fact]
    public void PaintingAFullStrengthDabReplacesWhatWasThere()
    {
        TerrainData data = Flat();
        new TerrainStroke(data, new TerrainBrush { Mode = TerrainBrushMode.Paint, Layer = 1, Radius = 20f, Strength = 1f, Falloff = 0f }).Dab(100f, 100f);
        new TerrainStroke(data, new TerrainBrush { Mode = TerrainBrushMode.Paint, Layer = 2, Radius = 5f, Strength = 1f, Falloff = 0f }).Dab(100f, 100f);

        Assert.Equal((2, 1f), data.LayerAt(100f, 100f));
        Assert.Equal((1, 1f), data.LayerAt(112f, 100f));
    }

    [Fact]
    public void ALayerAfterTheFourthPaintsTheSecondMapAndTakesFromTheFirst()
    {
        TerrainData data = Flat(40f, 6);
        var stroke = new TerrainStroke(data, new TerrainBrush { Mode = TerrainBrushMode.Paint, Layer = 5, Radius = 10f, Strength = 1f, Falloff = 0f });

        stroke.Dab(64f, 64f);

        Assert.Equal(2, data.Splats.Count);
        Assert.Equal(["hills.splat.png", "hills.splat2.png"], data.Asset.SplatFiles);
        Assert.Equal((5, 1f), data.LayerAt(64f, 64f));
        Assert.Equal(1f, data.Weights(64f, 64f).Sum(), 0.01f);
        Assert.Equal((0, 1f), data.LayerAt(200f, 200f));
    }

    // ---- Holes ----

    [Fact]
    public void DiggingCutsAHoleAndFillingClosesIt()
    {
        TerrainData data = Flat();
        Assert.False(data.IsHole(100f, 100f));

        new TerrainStroke(data, new TerrainBrush { Mode = TerrainBrushMode.DigHole, Radius = 8f, Falloff = 0f }).Dab(100f, 100f);

        Assert.NotNull(data.Holes);
        Assert.True(data.IsHole(100f, 100f));
        Assert.True(data.IsHole(104f, 100f));
        Assert.False(data.IsHole(120f, 100f));
        Assert.Equal("hills.holes.png", data.Asset.HolesFile);

        new TerrainStroke(data, new TerrainBrush { Mode = TerrainBrushMode.FillHole, Radius = 20f, Falloff = 0f }).Dab(100f, 100f);

        Assert.False(data.IsHole(100f, 100f));
        Assert.False(data.IsHole(104f, 100f));
    }

    [Fact]
    public void FillingAGroundThatHasNoHolesMakesNoMap()
    {
        TerrainData data = Flat();

        Assert.False(new TerrainStroke(data, new TerrainBrush { Mode = TerrainBrushMode.FillHole, Radius = 8f }).Dab(100f, 100f));
        Assert.Null(data.Holes);
    }

    // ---- Undo ----

    [Fact]
    public void AStrokeIsOneEditThatUndoesExactlyAndRedoes()
    {
        TerrainData data = Bumpy();
        ushort[] original = data.Heights.ToArray();
        var stroke = new TerrainStroke(data, new TerrainBrush { Mode = TerrainBrushMode.Raise, Radius = 40f, Strength = 0.7f, Falloff = 0.4f });
        for (float x = 60f; x < 200f; x += 10f)
        {
            stroke.Dab(x, 100f + (x * 0.2f));
        }

        TerrainEdit? edit = stroke.Finish();
        ushort[] edited = data.Heights.ToArray();

        Assert.NotNull(edit);
        Assert.NotEqual(original, edited);
        Assert.False(edit.ChangesMaps);
        Assert.False(edit.HeightsRect.IsEmpty);
        // Only tiles the stroke touched are kept: far fewer than the 25 tiles of the terrain.
        Assert.InRange(edit.TileCount, 1, 20);

        edit.Undo(data);
        Assert.Equal(original, data.Heights.ToArray());
        edit.Apply(data);
        Assert.Equal(edited, data.Heights.ToArray());
        edit.Undo(data);
        Assert.Equal(original, data.Heights.ToArray());
    }

    [Fact]
    public void UndoRestoresTheTreeAndTheRevisionsMoveSoCopiesFollow()
    {
        TerrainData data = Flat();
        (ushort min, ushort max) = data.NodeRaw(data.LevelCount - 1, 0, 0);
        int revision = data.HeightsRevision;
        var stroke = new TerrainStroke(data, new TerrainBrush { Mode = TerrainBrushMode.Raise, Radius = 12f, Strength = 1f, Falloff = 0f });
        stroke.Dab(50f, 50f);
        TerrainEdit edit = stroke.Finish()!;
        Assert.True(data.NodeRaw(data.LevelCount - 1, 0, 0).Max > max);

        edit.Undo(data);

        Assert.Equal((min, max), data.NodeRaw(data.LevelCount - 1, 0, 0));
        Assert.True(data.HeightsRevision > revision);
        Assert.NotNull(data.HeightsChangedSince(revision));
    }

    [Fact]
    public void PaintAndHoleStrokesUndoToo()
    {
        TerrainData data = Flat();
        var paint = new TerrainStroke(data, new TerrainBrush { Mode = TerrainBrushMode.Paint, Layer = 1, Radius = 30f, Strength = 1f, Falloff = 0f });
        paint.Dab(100f, 100f);
        TerrainEdit paintEdit = paint.Finish()!;
        var dig = new TerrainStroke(data, new TerrainBrush { Mode = TerrainBrushMode.DigHole, Radius = 10f, Falloff = 0f });
        dig.Dab(100f, 100f);
        TerrainEdit digEdit = dig.Finish()!;
        Assert.True(paintEdit.ChangesMaps);
        Assert.Equal(1, data.LayerAt(100f, 100f).Layer);
        Assert.True(data.IsHole(100f, 100f));

        digEdit.Undo(data);
        paintEdit.Undo(data);

        Assert.False(data.IsHole(100f, 100f));
        Assert.Equal((0, 1f), data.LayerAt(100f, 100f));
        paintEdit.Apply(data);
        digEdit.Apply(data);
        Assert.Equal(1, data.LayerAt(100f, 100f).Layer);
        Assert.True(data.IsHole(100f, 100f));
    }

    [Fact]
    public void AStrokeThatChangedNothingHasNoEditAndABigEditIsStoredDeflated()
    {
        TerrainData flat = Flat();
        var nothing = new TerrainStroke(flat, new TerrainBrush { Mode = TerrainBrushMode.Flatten, Radius = 10f, Strength = 1f, Falloff = 0f });
        nothing.Dab(50f, 50f);
        Assert.Null(nothing.Finish());

        TerrainData data = Flat();
        var raise = new TerrainStroke(data, new TerrainBrush { Mode = TerrainBrushMode.Raise, Radius = 100f, Strength = 1f, Falloff = 0f });
        raise.Dab(128f, 128f);
        TerrainEdit edit = raise.Finish()!;

        long raw = 2L * edit.TileCount * 64 * 64 * 2;
        Assert.True(edit.ByteSize < raw / 4, $"the edit holds {edit.ByteSize} bytes, raw it would be about {raw}");
    }

    [Fact]
    public void ReplacingEveryHeightIsOneEditThatUndoes()
    {
        TerrainData data = Bumpy();
        ushort[] original = data.Heights.ToArray();
        ushort[] other = original.Select(v => (ushort)(v / 2)).ToArray();

        TerrainEdit? edit = TerrainEdit.ReplaceHeights(data, other);

        Assert.Equal(other, data.Heights.ToArray());
        edit!.Undo(data);
        Assert.Equal(original, data.Heights.ToArray());
        Assert.Null(TerrainEdit.ReplaceHeights(data, original));
    }

    // ---- Save and reload ----

    [Fact]
    public void SavingWritesTheMapsAStrokeChangedAndTheyLoadBackTheSame()
    {
        string root = Path.Combine(Path.GetTempPath(), "weft-terrain-brush-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var files = new VirtualFileSystem();
            files.Mount("res://", new DirectorySource(root, writable: true));
            TerrainAsset asset = Asset();
            TerrainData data = TerrainData.Flat(asset, 20f);
            new TerrainStroke(data, new TerrainBrush { Mode = TerrainBrushMode.Raise, Radius = 30f, Strength = 1f, Falloff = 0.5f }).Dab(100f, 100f);
            new TerrainStroke(data, new TerrainBrush { Mode = TerrainBrushMode.Paint, Layer = 2, Radius = 30f, Strength = 0.8f }).Dab(100f, 100f);
            new TerrainStroke(data, new TerrainBrush { Mode = TerrainBrushMode.DigHole, Radius = 6f, Falloff = 0f }).Dab(150f, 150f);
            files.WriteAllText("res://hills.wter", data.Asset.ToXml());

            // A document that names the maps is what a load needs: the library writes it when painting made maps (TerrainLibrary.Save); here the test does.
            files.WriteAllText("res://hills.wter", data.Asset.ToXml());
            IReadOnlyList<string> written = data.Save(files, "res://hills.wter");

            Assert.Equal(["res://hills.heights.png", "res://hills.splat.png", "res://hills.holes.png"], written);
            TerrainData loaded = TerrainData.Load(files, "res://hills.wter");
            Assert.Equal(data.Heights.ToArray(), loaded.Heights.ToArray());
            Assert.Equal(data.Splats[0].Pixels, loaded.Splats[0].Pixels);
            Assert.Equal(data.Holes!.Pixels, loaded.Holes!.Pixels);
            Assert.Equal(2, loaded.LayerAt(100f, 100f).Layer);
            Assert.True(loaded.IsHole(150f, 150f));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // ---- Heightmap import ----

    [Fact]
    public void ARayThroughHolesStillMeetsTheGroundThere()
    {
        TerrainData data = Flat(40f);
        new TerrainStroke(data, new TerrainBrush { Mode = TerrainBrushMode.DigHole, Radius = 10f, Falloff = 0f }).Dab(100f, 100f);
        var origin = new Vector3(100f, 90f, 100f);

        Assert.False(data.Raycast(origin, -Vector3.UnitY, 200f, out _));
        Assert.True(data.Raycast(origin, -Vector3.UnitY, 200f, out TerrainHit hit, throughHoles: true));
        Assert.InRange(hit.Position.Y, 39.9f, 40.1f);
    }

    [Fact]
    public void ResamplingKeepsTheCornersAndInterpolatesBetween()
    {
        ushort[] source = [0, 1000, 2000, 3000];   // 2 x 2: a ramp in x of 1000 and in z of 2000

        ushort[] result = TerrainHeightmaps.Resample(source, 2, 2, 129);

        Assert.Equal(129 * 129, result.Length);
        Assert.Equal(0, result[0]);
        Assert.Equal(1000, result[128]);
        Assert.Equal(2000, result[128 * 129]);
        Assert.Equal(3000, result[(129 * 129) - 1]);
        Assert.Equal(1500, result[(64 * 129) + 64]);   // the middle is the average of the four
        Assert.Equal(new ushort[] { 5, 6, 7, 8 }, TerrainHeightmaps.Resample(new ushort[] { 5, 6, 7, 8 }, 2, 2, 2));  // the same size comes back as it is
    }

    [Fact]
    public void ASixteenBitAndAnEightBitPngAreImportedAndResampledToTheTerrain()
    {
        var wide = new ushort[200 * 100];
        for (int z = 0; z < 100; z++)
        {
            for (int x = 0; x < 200; x++)
            {
                wide[(z * 200) + x] = (ushort)(x * 300);
            }
        }

        ushort[] fromSixteen = TerrainHeightmaps.Import("wide.png", Png16.Encode(200, 100, wide), 129);
        var grey = new byte[64 * 64];
        for (int i = 0; i < grey.Length; i++)
        {
            grey[i] = (byte)((i % 64) * 4);
        }

        ushort[] fromEight = TerrainHeightmaps.Import("grey.png", Png.EncodeGrey(64, 64, grey), 129);

        Assert.Equal(129 * 129, fromSixteen.Length);
        Assert.Equal(0, fromSixteen[0]);
        Assert.InRange((int)fromSixteen[128], (199 * 300) - 1, (199 * 300) + 1);
        Assert.Equal(0, fromEight[0]);
        Assert.Equal(252 * 257, fromEight[128]);   // 63 * 4 = 252 spread over 16 bits
        Assert.True(fromEight[64] > fromEight[32]);
    }

    [Fact]
    public void AnImageWithMorePixelsThanAHeightmapCanHaveIsRefused()
    {
        ContentException refused = Assert.Throws<ContentException>(() => TerrainHeightmaps.Import("long.png", Png.EncodeGrey(Png16.MaxSide + 1, 1, new byte[Png16.MaxSide + 1]), 129));
        Assert.Contains("'long.png' is 16385x1", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ExportingGivesTheTerrainsOwnHeightmapBack()
    {
        TerrainData data = Bumpy();

        byte[] png = TerrainHeightmaps.Export(data);

        Assert.True(Png16.IsSixteenBitGrey(png, out int width, out _));
        Assert.Equal(Samples, width);
        Assert.Equal(data.Heights.ToArray(), TerrainHeightmaps.Import("out.png", png, Samples));
    }
}
