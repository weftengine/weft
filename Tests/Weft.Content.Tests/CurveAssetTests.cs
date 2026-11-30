using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Weft.Content.Assets;
using Weft.Content.Curves;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Content.Packs;
using Weft.Content.Xml;
using Weft.Core.Assets;
using Weft.Core.Numerics;
using Xunit;

namespace Weft.Content.Tests;

/// <summary>Curve documents (<c>.wcur</c>): reading and writing, the schema, the rules of the keys, hostile input, the UID, moves and the cooked pack.</summary>
public class CurveAssetTests
{
    /// <summary>Keeps the images a record names as they are, so that the project has an import (and a cooked pack has its index) without any native library.</summary>
    private sealed class FileImporter : IAssetImporter
    {
        public string Name => "file";

        public IReadOnlyList<string> Extensions { get; } = [".png"];

        public string Fingerprint => "1";

        public ImportResult? Import(ImportContext context) => new(context.Bytes.ToArray(), ".up");
    }

    private sealed class Project : IDisposable
    {
        private readonly TempFolder _folder = new();

        public Project()
        {
            Files = new VirtualFileSystem();
            Files.Mount("res://", new DirectorySource(_folder.Root, writable: true));
            Assets = new AssetDatabase(Files);
        }

        public VirtualFileSystem Files { get; }

        public AssetDatabase Assets { get; }

        public string Root => _folder.Root;

        public void Write(string path, string text) => _folder.Write(path, text);

        public string Read(string path) => File.ReadAllText(Path.Combine(_folder.Root, path));

        public ImportReport Import() => new AssetImporter(Files, [new FileImporter()]).Run();

        public AssetUid UidOf(string path) => AuthoredAssets.ReadUid(File.ReadAllBytes(Path.Combine(_folder.Root, path)));

        public void Dispose() => _folder.Dispose();
    }

    // The document of the manual: a pulse that rises and falls and starts again, with a gentle start and an even end.
    private const string Example = """
        <Curve version="1" uid="uid://4k2m9x7q1w3ze" postWrap="loop">
          <Key time="0" value="0" out="2" interpolation="cubic"/>
          <Key time="0.5" value="1" interpolation="cubic"/>
          <Key time="1" value="0"/>
        </Curve>
        """;

    private static CurveAsset Parse(string text) => CurveAsset.Parse(text, "c.wcur");

    private static string Refusal(string text) => Assert.Throws<ContentException>(() => Parse(text)).Message;

    private static string Doc(string attributes = "", string keys = "<Key time=\"0\" value=\"0\"/>") => $"<Curve {attributes}>{keys}</Curve>";

    private static string Keys(int count) => string.Concat(Enumerable.Range(0, count).Select(i => $"<Key time=\"{i}\" value=\"{i % 7}\"/>"));

    // ---- The format ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public void ItIsAnAuthoredFormatInTheTableWithItsSchemaEmbedded()
    {
        AssetFormat format = AssetFormats.Curve;

        Assert.Same(format, AssetFormats.Find("res://curves/ease.WCUR"));
        Assert.Equal(AssetFormKind.Authored, format.Kind);
        Assert.Equal("Curve", format.RootElement);
        Assert.Equal(1, format.Version);
        Assert.Equal(CookRule.Xml, format.Cook);
        Assert.Contains(".wcur", AuthoredAssets.Extensions);
        Assert.True(AuthoredAssets.IsAuthored("res://curves/ease.wcur"));
        Assert.Equal([".wcur"], AssetFormats.ExtensionsOfType("curve"));
        using Stream? schema = typeof(CurveAsset).Assembly.GetManifestResourceStream(format.SchemaResource!);
        Assert.NotNull(schema);
    }

    [Fact]
    public void TheDocumentOfTheManualReadsAsItIsWritten()
    {
        CurveAsset asset = Parse(Example);

        Assert.Equal(AssetUid.Parse("uid://4k2m9x7q1w3ze"), asset.Uid);
        Assert.Equal(1, asset.Version);
        Assert.Equal(CurveWrap.Clamp, asset.Curve.PreWrap);
        Assert.Equal(CurveWrap.Loop, asset.Curve.PostWrap);
        Assert.Equal(
            [
                new CurveKey(0, 0, 0, 2, CurveInterpolation.Cubic),
                new CurveKey(0.5f, 1, 0, 0, CurveInterpolation.Cubic),
                new CurveKey(1, 0, 0, 0, CurveInterpolation.Linear),
            ],
            asset.Curve.Keys);
        Assert.Equal(0, asset.Curve.Evaluate(0.0));
        Assert.Equal(1, asset.Curve.Evaluate(0.5));
        Assert.Equal(0.625, asset.Curve.Evaluate(0.25)); // halfway up the first cubic segment: 0.125 from its tangent and 0.5 from the two values
        Assert.Equal(0.5, asset.Curve.Evaluate(0.75));
        Assert.Equal(0.625, asset.Curve.Evaluate(1.25)); // the loop after the last key: 0.25 into the next cycle
        Assert.Equal(0, asset.Curve.Evaluate(-3.0)); // clamped before the first
    }

    [Fact]
    public void WhatIsLeftOutHasItsDefault()
    {
        CurveAsset asset = Parse(Doc(keys: "<Key time=\"1\" value=\"3\"/><Key time=\"2\" value=\"5\"/>"));

        Assert.True(asset.Uid.IsNone);
        Assert.Equal(1, asset.Version);
        Assert.Equal(CurveWrap.Clamp, asset.Curve.PreWrap);
        Assert.Equal(CurveWrap.Clamp, asset.Curve.PostWrap);
        Assert.Equal([new CurveKey(1, 3), new CurveKey(2, 5)], asset.Curve.Keys);
        Assert.All(asset.Curve.Keys, k => Assert.Equal(CurveInterpolation.Linear, k.Interpolation));
        Assert.Equal(4, asset.Curve.Evaluate(1.5));
    }

    [Theory]
    [InlineData("clamp", CurveWrap.Clamp)]
    [InlineData("loop", CurveWrap.Loop)]
    [InlineData("pingpong", CurveWrap.PingPong)]
    public void EveryWrapModeIsRead(string text, CurveWrap expected)
    {
        CurveAsset asset = Parse(Doc($"preWrap=\"{text}\" postWrap=\"{text}\""));

        Assert.Equal((expected, expected), (asset.Curve.PreWrap, asset.Curve.PostWrap));
    }

    [Theory]
    [InlineData("constant", CurveInterpolation.Constant)]
    [InlineData("linear", CurveInterpolation.Linear)]
    [InlineData("cubic", CurveInterpolation.Cubic)]
    public void EveryInterpolationIsRead(string text, CurveInterpolation expected) =>
        Assert.Equal(expected, Parse(Doc(keys: $"<Key time=\"0\" value=\"0\" interpolation=\"{text}\"/><Key time=\"1\" value=\"1\"/>")).Curve.Keys[0].Interpolation);

    [Fact]
    public void ABomAndCommentsAreFine()
    {
        string text = "\uFEFF<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<!-- a ramp -->\n<Curve>\n  <!-- first --><Key time=\"0\" value=\"0\"/>\n  <Key time=\"1\" value=\"1\"/>\n</Curve>\n";

        Assert.Equal(2, Parse(text).Curve.Keys.Count);
        Assert.Equal(2, CurveAsset.Parse(Encoding.UTF8.GetBytes(text), "c.wcur").Curve.Keys.Count);
    }

    [Fact]
    public void ADocumentWritesAndReadsBackTheSame()
    {
        CurveAsset original = new()
        {
            Uid = AssetUid.Parse("uid://4k2m9x7q1w3ze"),
            Curve = new Curve(
                [
                    new CurveKey(-1.5f, 0.1f, 0.25f, -3, CurveInterpolation.Cubic),
                    new CurveKey(0, 1e-7f, 0, 0, CurveInterpolation.Constant),
                    new CurveKey(2.125f, -4096.5f, 7, 0.001f),
                ],
                CurveWrap.PingPong,
                CurveWrap.Loop),
        };

        string xml = original.ToXml();
        CurveAsset back = Parse(xml);

        Assert.Equal(original.Uid, back.Uid);
        Assert.Equal(original.Curve.Keys, back.Curve.Keys);
        Assert.Equal((CurveWrap.PingPong, CurveWrap.Loop), (back.Curve.PreWrap, back.Curve.PostWrap));
        Assert.Equal(xml, back.ToXml());
        Assert.Contains("preWrap=\"pingpong\"", xml, StringComparison.Ordinal);
        Assert.DoesNotContain("version=\"2\"", xml, StringComparison.Ordinal);
    }

    [Fact]
    public void TheDefaultsAreNotWritten()
    {
        string xml = new CurveAsset { Curve = Curve.Line(0, 1) }.ToXml();

        Assert.DoesNotContain("Wrap", xml, StringComparison.Ordinal);
        Assert.DoesNotContain("interpolation", xml, StringComparison.Ordinal);
        Assert.DoesNotContain("uid", xml, StringComparison.Ordinal);
        Assert.DoesNotContain(" in=", xml, StringComparison.Ordinal);
        Assert.DoesNotContain(" out=", xml, StringComparison.Ordinal);
    }

    // ---- The schema and the rules of the keys -------------------------------------------------------------------------------------

    [Theory]
    [InlineData("<Curve/>", "Key")]
    [InlineData("<Curve><Key value=\"1\"/></Curve>", "time")]
    [InlineData("<Curve><Key time=\"0\"/></Curve>", "value")]
    [InlineData("<Curve><Key time=\"x\" value=\"0\"/></Curve>", "'x'")]
    [InlineData("<Curve><Key time=\"0\" value=\"NaN\"/></Curve>", "NaN")]
    [InlineData("<Curve><Key time=\"0\" value=\"INF\"/></Curve>", "INF")]
    [InlineData("<Curve><Key time=\"0\" value=\"0\" out=\"-INF\"/></Curve>", "INF")]
    [InlineData("<Curve><Key time=\"0\" value=\"0\" interpolation=\"quadratic\"/></Curve>", "quadratic")]
    [InlineData("<Curve><Key time=\"0\" value=\"0\" interpolation=\"Cubic\"/></Curve>", "Cubic")]
    [InlineData("<Curve preWrap=\"repeat\"><Key time=\"0\" value=\"0\"/></Curve>", "repeat")]
    [InlineData("<Curve uid=\"uid://nope\"><Key time=\"0\" value=\"0\"/></Curve>", "nope")]
    [InlineData("<Curve><Key time=\"0\" value=\"0\" tangent=\"1\"/></Curve>", "tangent")]
    [InlineData("<Curve color=\"red\"><Key time=\"0\" value=\"0\"/></Curve>", "color")]
    [InlineData("<Curve><Point time=\"0\" value=\"0\"/></Curve>", "Point")]
    [InlineData("<Curve><Key time=\"0\" value=\"0\"><Key time=\"1\" value=\"1\"/></Key></Curve>", "Key")]
    [InlineData("<Curve version=\"0\"><Key time=\"0\" value=\"0\"/></Curve>", "version")]
    [InlineData("<Curve version=\"one\"><Key time=\"0\" value=\"0\"/></Curve>", "one")]
    public void TheSchemaRefusesWhatItDoesNotDescribe(string text, string mention)
    {
        string message = Refusal(text);

        Assert.Contains(mention, message, StringComparison.Ordinal);
        Assert.Contains("c.wcur", message, StringComparison.Ordinal);
    }

    [Fact]
    public void ADocumentThatIsNotACurveOrIsNewerIsRefused()
    {
        Assert.Contains("not a curve", Refusal("<Material shader=\"res://s.slang\"/>"), StringComparison.Ordinal);
        Assert.Contains("version 2", Refusal(Doc("version=\"2\"")), StringComparison.Ordinal);
    }

    [Fact]
    public void TimesMustStrictlyIncreaseAndTheMessageSaysWhere()
    {
        string equal = Refusal("<Curve>\n<Key time=\"0\" value=\"0\"/>\n<Key time=\"1\" value=\"1\"/>\n<Key time=\"1\" value=\"2\"/>\n</Curve>");
        string back = Refusal(Doc(keys: "<Key time=\"2\" value=\"0\"/><Key time=\"1\" value=\"1\"/>"));

        Assert.Contains("line 4", equal, StringComparison.Ordinal);
        Assert.Contains("strictly increase", equal, StringComparison.Ordinal);
        Assert.Contains("strictly increase", back, StringComparison.Ordinal);
    }

    [Fact]
    public void ANumberTooLargeForAFloatIsRefused()
    {
        Assert.Contains("too large", Refusal(Doc(keys: "<Key time=\"0\" value=\"1e39\"/>")), StringComparison.Ordinal);
        Assert.Contains("too large", Refusal(Doc(keys: "<Key time=\"0\" value=\"0\" in=\"-1e300\"/>")), StringComparison.Ordinal);
        Assert.Equal(float.MaxValue, Parse(Doc(keys: "<Key time=\"0\" value=\"3.4028235e38\"/>")).Curve.Keys[0].Value);
    }

    [Fact]
    public void ANotWellFormedDocumentIsAContentError() =>
        Assert.IsAssignableFrom<ContentException>(Record.Exception(() => Parse("<Curve><Key time=\"0\" value=\"0\"></Curve>")));

    // ---- Hostile input ------------------------------------------------------------------------------------------------------------

    [Fact]
    public void ADocumentOverTheSizeLimitIsRefusedBeforeItIsParsed()
    {
        string text = Doc() + new string(' ', CurveAsset.MaxBytes);

        Assert.Contains("larger than", Refusal(text), StringComparison.Ordinal);
        Assert.Contains("larger than", Assert.Throws<ContentException>(() => CurveAsset.Parse(Encoding.UTF8.GetBytes(text).AsSpan(), "c.wcur")).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LoadNeverReadsMoreThanTheLimit()
    {
        using var project = new Project();
        project.Write("big.wcur", Doc() + new string('x', CurveAsset.MaxBytes));
        project.Write("small.wcur", Doc());

        Assert.Contains("larger than", Assert.Throws<ContentException>(() => CurveAsset.Load(project.Files, "res://big.wcur")).Message, StringComparison.Ordinal);
        Assert.Single(CurveAsset.Load(project.Files, "res://small.wcur").Curve.Keys);
        Assert.Throws<FileNotFoundException>(() => CurveAsset.Load(project.Files, "res://missing.wcur"));
    }

    [Fact]
    public void TheMostKeysAreFineAndOneMoreIsRefused()
    {
        string full = Doc(keys: Keys(Curve.MaxKeys));
        Assert.True(full.Length < CurveAsset.MaxBytes); // the key limit, not the size limit, is what stops the next one

        Assert.Equal(Curve.MaxKeys, Parse(full).Curve.Keys.Count);
        Assert.NotEmpty(Refusal(Doc(keys: Keys(Curve.MaxKeys + 1))));
        Assert.NotEmpty(Refusal(Doc(keys: Keys(100_000))));
    }

    [Fact]
    public void DeeplyNestedAndDoctypeDocumentsAreRefused()
    {
        string deep = "<Curve>" + string.Concat(Enumerable.Repeat("<A>", 500)) + string.Concat(Enumerable.Repeat("</A>", 500)) + "</Curve>";

        Assert.IsAssignableFrom<ContentException>(Record.Exception(() => Parse(deep)));
        Assert.IsAssignableFrom<ContentException>(Record.Exception(() => Parse("<!DOCTYPE Curve [<!ENTITY x \"1\">]><Curve><Key time=\"0\" value=\"&x;\"/></Curve>")));
    }

    [Fact]
    public void GarbageIsAContentErrorNotACrash()
    {
        byte[] cooked = XmlBinary.Write(XmlNode.Parse(Doc()));

        Assert.IsAssignableFrom<ContentException>(Record.Exception(() => CurveAsset.Parse(cooked.AsSpan(0, cooked.Length - 3), "c.wcur")));
        Assert.IsAssignableFrom<ContentException>(Record.Exception(() => CurveAsset.Parse([0xFF, 0xFE, 0x00, 0x01], "c.wcur")));
        Assert.IsAssignableFrom<ContentException>(Record.Exception(() => CurveAsset.Parse([], "c.wcur")));
    }

    [Fact]
    public void ARandomlyDamagedDocumentIsNeverAnythingButAContentError()
    {
        var random = new Random(8);
        byte[] text = Encoding.UTF8.GetBytes(Example);
        byte[] cooked = XmlBinary.Write(XmlNode.Parse(Example));
        foreach (byte[] source in new[] { text, cooked })
        {
            for (int i = 0; i < 300; i++)
            {
                byte[] damaged = (byte[])source.Clone();
                for (int k = random.Next(1, 4); k > 0; k--)
                {
                    damaged[random.Next(damaged.Length)] = (byte)random.Next(256);
                }

                Exception? error = Record.Exception(() => CurveAsset.Parse(damaged, "c.wcur"));
                Assert.True(error is null or ContentException, error?.ToString());
            }
        }
    }

    // ---- The UID, moves, the cooked pack --------------------------------------------------------------------------------------------

    private static Project WithCurve()
    {
        var project = new Project();
        project.Write("curves/ease.wcur", "<Curve version=\"1\">\n  <Key time=\"0\" value=\"0\" interpolation=\"cubic\"/>\n  <Key time=\"1\" value=\"1\"/>\n</Curve>\n");
        project.Write("ui/goblin.png", "goblin");
        project.Write("data/goblin.wdat", "<Enemy version=\"1\" name=\"Goblin\" speedCurve=\"res://curves/ease.wcur\"/>\n");
        project.Import();
        AssetUid curve = project.Assets.UidOf("res://curves/ease.wcur");
        project.Write("data/goblin.wdat", project.Read("data/goblin.wdat").Replace("res://curves/ease.wcur", $"res://curves/ease.wcur|{curve}", StringComparison.Ordinal));
        return project;
    }

    [Fact]
    public void ImportGivesACurveItsUidInTheDocumentAndKeepsWhatWasWritten()
    {
        using Project project = WithCurve();

        AssetUid uid = project.UidOf("curves/ease.wcur");

        Assert.False(uid.IsNone);
        Assert.Equal(uid, CurveAsset.Load(project.Files, "res://curves/ease.wcur").Uid);
        Assert.Equal(uid, project.Assets.UidOf("res://curves/ease.wcur"));
        Assert.StartsWith("<Curve version=\"1\"", project.Read("curves/ease.wcur"), StringComparison.Ordinal);
        Assert.Contains($"uid=\"{uid}\"", project.Read("curves/ease.wcur"), StringComparison.Ordinal);
        Assert.Equal("res://curves/ease.wcur", project.Assets.Resolve(AssetRef.FromUid(uid)));
    }

    [Fact]
    public void TheUidStaysWhenTheFileIsImportedAgainOrMovedAndWhatNamesItFollows()
    {
        using Project project = WithCurve();
        AssetUid uid = project.UidOf("curves/ease.wcur");
        string before = project.Read("data/goblin.wdat");

        project.Import();
        MoveReport moved = project.Assets.Move("res://curves/ease.wcur", "res://curves/enemies/ease.wcur");

        Assert.True(moved.Applied);
        Assert.Equal(uid, project.UidOf("curves/enemies/ease.wcur"));
        Assert.Equal(uid, CurveAsset.Load(project.Files, "res://curves/enemies/ease.wcur").Uid);
        Assert.Equal("res://curves/enemies/ease.wcur", project.Assets.Resolve(AssetRef.FromUid(uid)));
        Assert.Equal(["res://data/goblin.wdat"], moved.References.Documents);
        Assert.Equal(before.Replace("res://curves/ease.wcur|", "res://curves/enemies/ease.wcur|", StringComparison.Ordinal), project.Read("data/goblin.wdat"));
    }

    [Fact]
    public void ACurveMovedByHandIsFoundByItsUid()
    {
        using Project project = WithCurve();
        AssetUid uid = project.UidOf("curves/ease.wcur");
        Directory.CreateDirectory(Path.Combine(project.Root, "elsewhere"));
        File.Move(Path.Combine(project.Root, "curves", "ease.wcur"), Path.Combine(project.Root, "elsewhere", "e.wcur"));
        project.Assets.Refresh();

        Assert.Equal("res://elsewhere/e.wcur", project.Assets.Resolve(new AssetRef("res://curves/ease.wcur", uid)));
    }

    [Fact]
    public void ACookedPackHoldsACurveAsBinaryXmlThatReadsBackTheSame()
    {
        using Project project = WithCurve();
        using var outFolder = new TempFolder();
        string output = Path.Combine(outFolder.Root, "game.wpak");

        PackReport report = GamePacker.Pack(new PackRequest { Folder = project.Root, Output = output, Cooked = true });

        using var pack = PackSource.Open(report.Parts[0]);
        var files = new VirtualFileSystem();
        files.Mount("res://", pack);
        byte[] cooked = files.ReadAllBytes("res://curves/ease.wcur");
        Assert.True(XmlBinary.IsBinary(cooked));
        Assert.Equal(3, report.CookedDocuments); // the curve, the data record and the UID list

        CurveAsset fromPack = CurveAsset.Load(files, "res://curves/ease.wcur");
        CurveAsset fromFolder = CurveAsset.Load(project.Files, "res://curves/ease.wcur");
        Assert.Equal(fromFolder.ToXml(), fromPack.ToXml());
        Assert.Equal(fromFolder.Curve.Keys, fromPack.Curve.Keys);
        Assert.Equal(project.UidOf("curves/ease.wcur"), fromPack.Uid);
        Assert.Equal(fromPack.Uid, AuthoredAssets.ReadUid(cooked));
    }

    [Fact]
    public void ACurveParsedFromCookedBytesIsTheOneParsedFromText()
    {
        byte[] cooked = XmlBinary.Write(XmlNode.Parse(Example));

        CurveAsset fromCooked = CurveAsset.Parse(cooked, "c.wcur");

        Assert.True(XmlBinary.IsBinary(cooked));
        Assert.Equal(Parse(Example).ToXml(), fromCooked.ToXml());
        Assert.Equal(Parse(Example).Curve.Keys, fromCooked.Curve.Keys);
        Assert.Equal(AssetUid.Parse("uid://4k2m9x7q1w3ze"), AuthoredAssets.ReadUid(cooked));
        for (double t = -0.5; t < 2.5; t += 0.0625)
        {
            Assert.Equal(Parse(Example).Curve.Evaluate(t), fromCooked.Curve.Evaluate(t));
        }
    }
}
