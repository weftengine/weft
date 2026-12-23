using System;
using System.IO;
using System.Linq;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Terrain;
using Weft.Content.Xml;
using Weft.Core.Assets;
using Xunit;

namespace Weft.Content.Tests;

/// <summary>The <c>.wter</c> document: what it reads, what it refuses and how it is written back.</summary>
public sealed class TerrainAssetTests
{
    private const string Everything = """
        <Terrain version="1" uid="uid://4k2m9x7q1w3ze" size="512" samples="513" minHeight="-10" maxHeight="200.5">
          <Heights file="maps/hill.heights.png"/>
          <Splat file="maps/hill.splat.png"/>
          <Splat file="maps/hill.splat2.png"/>
          <Holes file="maps/hill.holes.png"/>
          <Layer material="res://materials/grass.wmat" tiling="8"/>
          <Layer material="res://materials/rock.wmat"/>
        </Terrain>
        """;

    private static TerrainAsset Parse(string text, string origin = "hill.wter") => TerrainAsset.Parse(text, origin);

    private static string Refusal(string text) => Assert.ThrowsAny<ContentException>(() => Parse(text, "bad.wter")).Message;

    private static string Wrap(string children, string attributes = "") => $"<Terrain version=\"1\"{attributes}>{children}</Terrain>";

    [Fact]
    public void EveryAttributeAndElementIsRead()
    {
        TerrainAsset asset = Parse(Everything);

        Assert.Equal(1, asset.Version);
        Assert.Equal(AssetUid.Parse("uid://4k2m9x7q1w3ze"), asset.Uid);
        Assert.Equal(512f, asset.Size);
        Assert.Equal(513, asset.Samples);
        Assert.Equal(-10f, asset.MinHeight);
        Assert.Equal(200.5f, asset.MaxHeight);
        Assert.Equal("maps/hill.heights.png", asset.HeightsFile);
        Assert.Equal(["maps/hill.splat.png", "maps/hill.splat2.png"], asset.SplatFiles);
        Assert.Equal("maps/hill.holes.png", asset.HolesFile);
        Assert.Equal(2, asset.Layers.Count);
        Assert.Equal("res://materials/grass.wmat", asset.Layers[0].Material.Path);
        Assert.Equal(8f, asset.Layers[0].Tiling);
        Assert.Equal(TerrainLayer.DefaultTiling, asset.Layers[1].Tiling);
        Assert.Equal(1f, asset.CellSize);
        Assert.Equal(210.5f, asset.HeightRange);
    }

    [Fact]
    public void DefaultsApplyWhenAttributesAreMissing()
    {
        TerrainAsset asset = Parse(Wrap("<Heights file=\"a.heights.png\"/>"));

        Assert.Equal((TerrainAsset.DefaultSize, TerrainAsset.DefaultSamples, TerrainAsset.DefaultMinHeight, TerrainAsset.DefaultMaxHeight), (asset.Size, asset.Samples, asset.MinHeight, asset.MaxHeight));
        Assert.Empty(asset.SplatFiles);
        Assert.Null(asset.HolesFile);
        Assert.Empty(asset.Layers);
        Assert.True(asset.Uid.IsNone);
    }

    [Fact]
    public void ItWritesBackWhatItReads()
    {
        TerrainAsset first = Parse(Everything);
        string xml = first.ToXml();
        TerrainAsset second = Parse(xml);

        Assert.Equal(first.ToXml(), second.ToXml());
        Assert.Equal(first.Uid, second.Uid);
        Assert.Equal(first.Samples, second.Samples);
        Assert.Equal(first.Layers, second.Layers);
        Assert.Equal(first.SplatFiles, second.SplatFiles);
        Assert.Equal(first.HolesFile, second.HolesFile);
        Assert.DoesNotContain("\r", xml, StringComparison.Ordinal);
    }

    [Fact]
    public void DefaultsAreLeftOutOfTheDocument()
    {
        string xml = TerrainAsset.Starter(AssetUid.New(), "hill").ToXml();

        Assert.DoesNotContain("size=", xml, StringComparison.Ordinal);
        Assert.DoesNotContain("samples=", xml, StringComparison.Ordinal);
        Assert.Contains("hill.heights.png", xml, StringComparison.Ordinal);
    }

    [Fact]
    public void TheStarterIsTheTerrainTheEditorCreates()
    {
        AssetUid uid = AssetUid.New();
        TerrainAsset asset = TerrainAsset.Starter(uid, "meadow");

        Assert.Equal(uid, asset.Uid);
        Assert.Equal((256f, 257, -32f, 96f), (asset.Size, asset.Samples, asset.MinHeight, asset.MaxHeight));
        Assert.Equal("meadow.heights.png", asset.HeightsFile);
        Assert.Empty(asset.Layers);
        Assert.Equal(uid, Parse(asset.ToXml()).Uid);
    }

    [Fact]
    public void ACookedDocumentIsReadLikeTheText()
    {
        TerrainAsset asset = Parse(Everything);
        byte[] cooked = XmlBinary.Write(asset.ToNode());

        Assert.True(XmlBinary.IsBinary(cooked));
        Assert.Equal(asset.ToXml(), TerrainAsset.Parse(cooked, "hill.wter").ToXml());
    }

    [Fact]
    public void MapsAreNamedRelativeToTheDocument()
    {
        TerrainAsset asset = Parse(Everything);

        Assert.Equal("res://levels/maps/hill.heights.png", TerrainAsset.MapPath("res://levels/hill.wter", asset.HeightsFile));
        Assert.Equal(
            ["res://levels/maps/hill.heights.png", "res://levels/maps/hill.splat.png", "res://levels/maps/hill.splat2.png", "res://levels/maps/hill.holes.png"],
            asset.MapPaths("res://levels/hill.wter"));
        Assert.Equal("res://a.heights.png", TerrainMaps.HeightsOf("res://a.wter"));
        Assert.Equal("mod://x/a.splat.png", TerrainMaps.SplatOf("mod://x/a.wter"));
        Assert.Equal("res://a.splat2.png", TerrainMaps.Splat2Of("res://a.wter"));
        Assert.Equal("res://a.holes.png", TerrainMaps.HolesOf("res://a.wter"));
    }

    [Fact]
    public void ALoadedFileComesFromTheFileSystem()
    {
        using var folder = new TempFolder();
        folder.Write("hill.wter", Everything);
        var files = new VirtualFileSystem();
        files.Mount("res://", new DirectorySource(folder.Root));

        Assert.Equal(513, TerrainAsset.Load(files, "res://hill.wter").Samples);
    }

    [Fact]
    public void AFileThatIsTooBigIsNotRead()
    {
        string padding = new(' ', TerrainAsset.MaxBytes + 10);
        ContentException e = Assert.Throws<ContentException>(() => Parse(Wrap("<Heights file=\"a.png\"/>") + padding, "huge.wter"));
        Assert.Contains("huge.wter", e.Message, StringComparison.Ordinal);
    }

    // ---- What is refused, each with the file in the message ----

    public static TheoryData<string, string> Refused() => new()
    {
        { "not xml at all", "bad.wter" },
        { "<Effect version=\"1\"><Heights file=\"a.png\"/></Effect>", "bad.wter" },
        { Wrap(""), "Heights" },
        { Wrap("<Heights file=\"a.heights.png\"/><Heights file=\"b.heights.png\"/>"), "bad.wter" },
        { Wrap("<Heights file=\"a.heights.png\"/>", " samples=\"200\""), "samples" },
        { Wrap("<Heights file=\"a.heights.png\"/>", " samples=\"65\""), "samples" },
        { Wrap("<Heights file=\"a.heights.png\"/>", " samples=\"16385\""), "samples" },
        { Wrap("<Heights file=\"a.heights.png\"/>", " samples=\"many\""), "samples" },
        { Wrap("<Heights file=\"a.heights.png\"/>", " size=\"0\""), "size" },
        { Wrap("<Heights file=\"a.heights.png\"/>", " size=\"-5\""), "size" },
        { Wrap("<Heights file=\"a.heights.png\"/>", " size=\"huge\""), "size" },
        { Wrap("<Heights file=\"a.heights.png\"/>", " minHeight=\"50\" maxHeight=\"50\""), "minHeight" },
        { Wrap("<Heights file=\"a.heights.png\"/>", " minHeight=\"60\" maxHeight=\"50\""), "minHeight" },
        { Wrap("<Heights file=\"a.heights.png\"/>", " minHeight=\"-1e9\""), "minHeight" },
        { Wrap("<Heights file=\"a.heights.png\"/>", " uid=\"nonsense\""), "uid" },
        { Wrap("<Heights file=\"a.heights.png\"/><Splat file=\"a.splat.png\"/><Splat file=\"b.png\"/><Splat file=\"c.png\"/>"), "bad.wter" },
        { Wrap("<Heights file=\"a.heights.png\"/><Holes file=\"h.png\"/><Holes file=\"i.png\"/>"), "bad.wter" },
        { Wrap("<Heights file=\"a.heights.png\"/><Layer/>"), "material" },
        { Wrap("<Heights file=\"a.heights.png\"/><Layer material=\"res://m.wmat\" tiling=\"0\"/>"), "tiling" },
        { Wrap("<Heights file=\"a.heights.png\"/><Layer material=\"res://m.wmat\" tiling=\"-2\"/>"), "tiling" },
        { Wrap("<Heights file=\"a.heights.png\"/><Layer material=\"res://rock.png\"/>"), "material" },
        { Wrap("<Heights file=\"a.heights.png\"/><Layer material=\"\"/>"), "material" },
        { Wrap("<Heights file=\"a.heights.png\"/>" + string.Concat(Enumerable.Repeat("<Layer material=\"res://m.wmat\"/>", 9))), "bad.wter" },
        { Wrap("<Heights file=\"a.heights.png\"/><Bogus/>"), "Bogus" },
        { Wrap("<Heights file=\"a.heights.png\" extra=\"1\"/>"), "extra" },
        { Wrap("<Heights/>"), "file" },
        { Wrap("<Heights file=\"a.heights.tif\"/>"), "PNG" },
        { Wrap("<Heights file=\"res://a.heights.png\"/>"), "relative" },
        { Wrap("<Heights file=\"/a.heights.png\"/>"), "relative" },
        { Wrap("<Heights file=\"C:/a.heights.png\"/>"), "relative" },
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public void ABadDocumentIsRefusedAndTheFileIsNamed(string text, string mentions)
    {
        string message = Refusal(text);

        Assert.Contains("bad.wter", message, StringComparison.Ordinal);
        Assert.Contains(mentions, message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(129)]
    [InlineData(257)]
    [InlineData(513)]
    [InlineData(1025)]
    [InlineData(2049)]
    [InlineData(4097)]
    [InlineData(8193)]
    public void EveryPowerOfTwoPlusOneIsAcceptedFromTheSmallestToTheLargest(int samples)
    {
        Assert.Equal(samples, Parse(Wrap("<Heights file=\"a.heights.png\"/>", $" samples=\"{samples}\"")).Samples);
        Assert.True(TerrainAsset.IsValidSamples(samples));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65)]
    [InlineData(128)]
    [InlineData(200)]
    [InlineData(256)]
    [InlineData(1024)]
    [InlineData(16385)]
    public void OtherNumbersOfSamplesAreNotValid(int samples) => Assert.False(TerrainAsset.IsValidSamples(samples));

    [Fact]
    public void TheFormatIsInTheTableOfFormats()
    {
        AssetFormat format = AssetFormats.Terrain;

        Assert.Equal(".wter", format.Extension);
        Assert.Equal(AssetFormKind.Authored, format.Kind);
        Assert.Equal("Terrain", format.RootElement);
        Assert.Equal("terrain", format.AssetType);
        Assert.Same(format, AssetFormats.Find("res://levels/hill.wter"));
        Assert.True(AuthoredAssets.IsAuthored("res://levels/hill.wter"));
    }

    [Fact]
    public void TheSchemaIsEmbeddedAndDescribesTheDocument()
    {
        using Stream stream = typeof(AssetFormats).Assembly.GetManifestResourceStream(AssetFormats.Terrain.SchemaResource!) ?? throw new InvalidOperationException("The schema is not embedded.");
        using var reader = new StreamReader(stream);
        var set = new SchemaSet();
        set.LoadText(reader.ReadToEnd(), "terrain.xsd");

        Assert.True(set.HasElement("Terrain"));
        Assert.Equal(TerrainAsset.MaxLayers, Parse(Wrap("<Heights file=\"a.heights.png\"/>" + string.Concat(Enumerable.Repeat("<Layer material=\"res://m.wmat\"/>", TerrainAsset.MaxLayers)))).Layers.Count);
    }
}
