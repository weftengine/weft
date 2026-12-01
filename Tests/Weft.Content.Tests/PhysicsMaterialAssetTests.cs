using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Content.Packs;
using Weft.Content.PhysicsMaterials;
using Weft.Content.Xml;
using Weft.Core.Assets;
using Xunit;

namespace Weft.Content.Tests;

/// <summary>Physics material documents (<c>.wphy</c>): reading and writing, the schema and its ranges, parents with overrides, cycles and depth, hostile input, the UID, moves and the cooked pack.</summary>
public class PhysicsMaterialAssetTests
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

        public ResolvedPhysicsMaterial Resolve(string path) => PhysicsMaterialAsset.Load(Files, path).Resolve(Assets, path);

        public void Dispose() => _folder.Dispose();
    }

    // The document of the manual: ice that is slippery, a little bouncy and light.
    private const string Example = """
        <PhysicsMaterial version="1" uid="uid://4k2m9x7q1w3ze" friction="0.05" restitution="0.1" density="917" surface="ice"/>
        """;

    private static PhysicsMaterialAsset Parse(string text) => PhysicsMaterialAsset.Parse(text, "m.wphy");

    private static string Refusal(string text) => Assert.Throws<ContentException>(() => Parse(text)).Message;

    private static string Doc(string attributes = "") => $"<PhysicsMaterial {attributes}/>";

    // ---- The format ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public void ItIsAnAuthoredFormatInTheTableWithItsSchemaEmbedded()
    {
        AssetFormat format = AssetFormats.PhysicsMaterial;

        Assert.Same(format, AssetFormats.Find("res://physics/ice.WPHY"));
        Assert.Equal(".wphy", format.Extension);
        Assert.Equal(AssetFormKind.Authored, format.Kind);
        Assert.Equal("PhysicsMaterial", format.RootElement);
        Assert.Equal(1, format.Version);
        Assert.Equal(CookRule.Xml, format.Cook);
        Assert.Equal("physicsmaterial", format.AssetType);
        Assert.Contains(".wphy", AuthoredAssets.Extensions);
        Assert.True(AuthoredAssets.IsAuthored("res://physics/ice.wphy"));
        Assert.Equal([".wphy"], AssetFormats.ExtensionsOfType("physicsmaterial"));
        using Stream? schema = typeof(PhysicsMaterialAsset).Assembly.GetManifestResourceStream(format.SchemaResource!);
        Assert.NotNull(schema);
        Assert.Equal("PhysicsMaterials/phys.xsd", format.SchemaResource);
    }

    [Fact]
    public void TheDocumentOfTheManualReadsAsItIsWritten()
    {
        PhysicsMaterialAsset asset = Parse(Example);

        Assert.Equal(AssetUid.Parse("uid://4k2m9x7q1w3ze"), asset.Uid);
        Assert.Equal(1, asset.Version);
        Assert.True(asset.Parent.IsEmpty);
        Assert.Equal(0.05f, asset.Friction);
        Assert.Equal(0.1f, asset.Restitution);
        Assert.Equal(917f, asset.Density);
        Assert.Equal("ice", asset.Surface);
    }

    [Fact]
    public void WhatIsLeftOutIsNullInTheDocumentAndTheDefaultWhenResolved()
    {
        PhysicsMaterialAsset asset = Parse(Doc());

        Assert.True(asset.Uid.IsNone);
        Assert.Equal(1, asset.Version);
        Assert.Null(asset.Friction);
        Assert.Null(asset.Restitution);
        Assert.Null(asset.Density);
        Assert.Null(asset.Surface);

        using var project = new Project();
        project.Write("p/plain.wphy", Doc());
        ResolvedPhysicsMaterial resolved = project.Resolve("res://p/plain.wphy");
        Assert.Equal(0.5f, resolved.Friction);
        Assert.Equal(0f, resolved.Restitution);
        Assert.Equal(1000f, resolved.Density);
        Assert.Equal("", resolved.Surface);
        Assert.Equal(["res://p/plain.wphy"], resolved.Chain);
        Assert.Equal((PhysicsMaterialAsset.DefaultFriction, PhysicsMaterialAsset.DefaultRestitution, PhysicsMaterialAsset.DefaultDensity), (0.5f, 0f, 1000f));
    }

    [Theory]
    [InlineData("friction=\"0\"", 0f)]
    [InlineData("friction=\"10\"", 10f)]
    [InlineData("friction=\"2.5\"", 2.5f)]
    public void FrictionIsReadWithinItsRange(string attribute, float expected) => Assert.Equal(expected, Parse(Doc(attribute)).Friction);

    [Theory]
    [InlineData("restitution=\"0\"", 0f)]
    [InlineData("restitution=\"1\"", 1f)]
    [InlineData("restitution=\"0.75\"", 0.75f)]
    public void RestitutionIsReadWithinItsRange(string attribute, float expected) => Assert.Equal(expected, Parse(Doc(attribute)).Restitution);

    [Theory]
    [InlineData("density=\"0.001\"", 0.001f)]
    [InlineData("density=\"100000\"", 100000f)]
    [InlineData("density=\"2700\"", 2700f)]
    public void DensityIsReadWithinItsRange(string attribute, float expected) => Assert.Equal(expected, Parse(Doc(attribute)).Density);

    [Theory]
    [InlineData("a")]
    [InlineData("wood.hollow")]
    [InlineData("Metal_Plate-2")]
    public void SurfaceNamesAreLettersDigitsAndSeparators(string name) => Assert.Equal(name, Parse(Doc($"surface=\"{name}\"")).Surface);

    [Fact]
    public void ABomAndCommentsAreFine()
    {
        string text = "\uFEFF<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<!-- sticky -->\n<PhysicsMaterial friction=\"2\"/>\n";

        Assert.Equal(2f, Parse(text).Friction);
        Assert.Equal(2f, PhysicsMaterialAsset.Parse(Encoding.UTF8.GetBytes(text), "m.wphy").Friction);
    }

    [Fact]
    public void ADocumentWritesAndReadsBackTheSame()
    {
        PhysicsMaterialAsset original = new()
        {
            Uid = AssetUid.Parse("uid://4k2m9x7q1w3ze"),
            Parent = new AssetRef("res://physics/base.wphy", AssetUid.Parse("uid://4k2m9x7q1w3zg")),
            Friction = 0.123456f,
            Restitution = 0.9f,
            Density = 7850.5f,
            Surface = "steel",
        };

        string xml = original.ToXml();
        PhysicsMaterialAsset back = Parse(xml);

        Assert.Equal(original.Uid, back.Uid);
        Assert.Equal(original.Parent, back.Parent);
        Assert.Equal((original.Friction, original.Restitution, original.Density, original.Surface), (back.Friction, back.Restitution, back.Density, back.Surface));
        Assert.Equal(xml, back.ToXml());
        Assert.StartsWith("<PhysicsMaterial version=\"1\"", xml, StringComparison.Ordinal);
    }

    [Fact]
    public void WhatIsNotSetIsNotWritten()
    {
        string xml = new PhysicsMaterialAsset { Friction = 1 }.ToXml();

        Assert.DoesNotContain("uid", xml, StringComparison.Ordinal);
        Assert.DoesNotContain("parent", xml, StringComparison.Ordinal);
        Assert.DoesNotContain("restitution", xml, StringComparison.Ordinal);
        Assert.DoesNotContain("density", xml, StringComparison.Ordinal);
        Assert.DoesNotContain("surface", xml, StringComparison.Ordinal);
        Assert.Contains("friction=\"1\"", xml, StringComparison.Ordinal);
    }

    // ---- The schema ---------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("friction=\"-0.1\"", "friction")]
    [InlineData("friction=\"10.5\"", "friction")]
    [InlineData("friction=\"NaN\"", "NaN")]
    [InlineData("friction=\"INF\"", "INF")]
    [InlineData("friction=\"grippy\"", "grippy")]
    [InlineData("friction=\"\"", "friction")]
    [InlineData("restitution=\"-1\"", "restitution")]
    [InlineData("restitution=\"1.01\"", "restitution")]
    [InlineData("restitution=\"-INF\"", "INF")]
    [InlineData("density=\"0\"", "density")]
    [InlineData("density=\"-5\"", "density")]
    [InlineData("density=\"100001\"", "density")]
    [InlineData("density=\"1e39\"", "density")]
    [InlineData("density=\"NaN\"", "NaN")]
    [InlineData("surface=\"\"", "surface")]
    [InlineData("surface=\"1ice\"", "1ice")]
    [InlineData("surface=\"has space\"", "has space")]
    [InlineData("surface=\"a/b\"", "a/b")]
    [InlineData("uid=\"uid://nope\"", "nope")]
    [InlineData("version=\"0\"", "version")]
    [InlineData("version=\"one\"", "one")]
    [InlineData("combine=\"min\"", "combine")]
    [InlineData("sound=\"res://a.ogg\"", "sound")]
    public void TheSchemaRefusesWhatItDoesNotDescribe(string attributes, string mention)
    {
        string message = Refusal(Doc(attributes));

        Assert.Contains(mention, message, StringComparison.Ordinal);
        Assert.Contains("m.wphy", message, StringComparison.Ordinal);
    }

    [Fact]
    public void ASurfaceNameLongerThanTheLimitIsRefusedAndTheLongestIsFine()
    {
        Assert.Equal(PhysicsMaterialAsset.MaxSurfaceLength, Parse(Doc($"surface=\"{new string('a', PhysicsMaterialAsset.MaxSurfaceLength)}\"")).Surface!.Length);
        Assert.Contains("surface", Refusal(Doc($"surface=\"{new string('a', PhysicsMaterialAsset.MaxSurfaceLength + 1)}\"")), StringComparison.Ordinal);
    }

    [Fact]
    public void ElementsInsideAreRefused() => Assert.Contains("Surface", Refusal("<PhysicsMaterial><Surface name=\"ice\"/></PhysicsMaterial>"), StringComparison.Ordinal);

    [Fact]
    public void ADocumentThatIsNotAPhysicsMaterialOrIsNewerIsRefused()
    {
        Assert.Contains("not a physics material", Refusal("<Curve><Key time=\"0\" value=\"0\"/></Curve>"), StringComparison.Ordinal);
        Assert.Contains("version 2", Refusal(Doc("version=\"2\"")), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("parent=\"not|a|ref\"")]
    [InlineData("parent=\"res://m/other.wmat\"")]
    [InlineData("parent=\"res://m/other.png\"")]
    [InlineData("parent=\"\"")]
    public void AParentThatIsNotAPhysicsMaterialReferenceIsRefused(string attribute) => Assert.NotEmpty(Refusal(Doc(attribute)));

    [Fact]
    public void AParentMayBeAPathAUidOrBoth()
    {
        Assert.Equal("res://m/a.wphy", Parse(Doc("parent=\"res://m/a.wphy\"")).Parent.Path);
        Assert.Equal(AssetUid.Parse("uid://4k2m9x7q1w3ze"), Parse(Doc("parent=\"uid://4k2m9x7q1w3ze\"")).Parent.Uid);
        AssetRef both = Parse(Doc("parent=\"res://m/a.wphy|uid://4k2m9x7q1w3ze\"")).Parent;
        Assert.Equal(("res://m/a.wphy", AssetUid.Parse("uid://4k2m9x7q1w3ze")), (both.Path, both.Uid));
    }

    [Fact]
    public void ANotWellFormedDocumentIsAContentError() =>
        Assert.IsAssignableFrom<ContentException>(Record.Exception(() => Parse("<PhysicsMaterial friction=\"1\"></Other>")));

    // ---- Hostile input ------------------------------------------------------------------------------------------------------------

    [Fact]
    public void ADocumentOverTheSizeLimitIsRefusedBeforeItIsParsed()
    {
        string text = Doc() + new string(' ', PhysicsMaterialAsset.MaxBytes);

        Assert.Contains("larger than", Refusal(text), StringComparison.Ordinal);
        Assert.Contains("larger than", Assert.Throws<ContentException>(() => PhysicsMaterialAsset.Parse(Encoding.UTF8.GetBytes(text).AsSpan(), "m.wphy")).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LoadNeverReadsMoreThanTheLimit()
    {
        using var project = new Project();
        project.Write("big.wphy", Doc() + new string('x', PhysicsMaterialAsset.MaxBytes));
        project.Write("small.wphy", Doc("friction=\"1\""));

        Assert.Contains("larger than", Assert.Throws<ContentException>(() => PhysicsMaterialAsset.Load(project.Files, "res://big.wphy")).Message, StringComparison.Ordinal);
        Assert.Equal(1f, PhysicsMaterialAsset.Load(project.Files, "res://small.wphy").Friction);
        Assert.Throws<FileNotFoundException>(() => PhysicsMaterialAsset.Load(project.Files, "res://missing.wphy"));
    }

    [Fact]
    public void DeeplyNestedAndDoctypeDocumentsAreRefused()
    {
        string deep = "<PhysicsMaterial>" + string.Concat(Enumerable.Repeat("<A>", 500)) + string.Concat(Enumerable.Repeat("</A>", 500)) + "</PhysicsMaterial>";

        Assert.IsAssignableFrom<ContentException>(Record.Exception(() => Parse(deep)));
        Assert.IsAssignableFrom<ContentException>(Record.Exception(() => Parse("<!DOCTYPE PhysicsMaterial [<!ENTITY x \"1\">]><PhysicsMaterial friction=\"&x;\"/>")));
    }

    [Fact]
    public void GarbageIsAContentErrorNotACrash()
    {
        byte[] cooked = XmlBinary.Write(XmlNode.Parse(Example));

        Assert.IsAssignableFrom<ContentException>(Record.Exception(() => PhysicsMaterialAsset.Parse(cooked.AsSpan(0, cooked.Length - 3), "m.wphy")));
        Assert.IsAssignableFrom<ContentException>(Record.Exception(() => PhysicsMaterialAsset.Parse([0xFF, 0xFE, 0x00, 0x01], "m.wphy")));
        Assert.IsAssignableFrom<ContentException>(Record.Exception(() => PhysicsMaterialAsset.Parse([], "m.wphy")));
    }

    [Fact]
    public void ARandomlyDamagedDocumentIsNeverAnythingButAContentError()
    {
        var random = new Random(12);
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

                Exception? error = Record.Exception(() => PhysicsMaterialAsset.Parse(damaged, "m.wphy"));
                Assert.True(error is null or ContentException, error?.ToString());
            }
        }
    }

    // ---- Parents ------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void AChildOverridesWhatItSetsAndKeepsTheRest()
    {
        using var project = new Project();
        project.Write("p/ground.wphy", Doc("friction=\"0.8\" restitution=\"0.2\" density=\"1800\" surface=\"dirt\""));
        project.Write("p/mud.wphy", Doc("parent=\"res://p/ground.wphy\" friction=\"0.3\" surface=\"mud\""));

        ResolvedPhysicsMaterial mud = project.Resolve("res://p/mud.wphy");

        Assert.Equal(0.3f, mud.Friction);
        Assert.Equal(0.2f, mud.Restitution);
        Assert.Equal(1800f, mud.Density);
        Assert.Equal("mud", mud.Surface);
        Assert.Equal(["res://p/mud.wphy", "res://p/ground.wphy"], mud.Chain);
    }

    [Fact]
    public void ZeroIsAnOverrideLikeAnyOtherValue()
    {
        using var project = new Project();
        project.Write("p/a.wphy", Doc("friction=\"0.8\" restitution=\"0.5\""));
        project.Write("p/b.wphy", Doc("parent=\"res://p/a.wphy\" friction=\"0\" restitution=\"0\""));

        ResolvedPhysicsMaterial b = project.Resolve("res://p/b.wphy");

        Assert.Equal((0f, 0f), (b.Friction, b.Restitution));
    }

    [Fact]
    public void ChainsOfParentsAreLaidOverOneAnotherFromTheTop()
    {
        using var project = new Project();
        project.Write("p/a.wphy", Doc("friction=\"1\" restitution=\"0.1\" density=\"100\" surface=\"a\""));
        project.Write("p/b.wphy", Doc("parent=\"res://p/a.wphy\" restitution=\"0.2\" density=\"200\""));
        project.Write("p/c.wphy", Doc("parent=\"res://p/b.wphy\" density=\"300\""));

        ResolvedPhysicsMaterial c = project.Resolve("res://p/c.wphy");

        Assert.Equal((1f, 0.2f, 300f, "a"), (c.Friction, c.Restitution, c.Density, c.Surface));
        Assert.Equal(["res://p/c.wphy", "res://p/b.wphy", "res://p/a.wphy"], c.Chain);
    }

    [Fact]
    public void AParentIsFoundByItsUidWhenItsPathNoLongerLeadsAnywhere()
    {
        using var project = new Project();
        project.Write("p/base.wphy", "<PhysicsMaterial friction=\"2\"/>");
        project.Write("p/base.png", "x");
        project.Import();
        AssetUid baseUid = project.UidOf("p/base.wphy");
        project.Write("p/child.wphy", $"<PhysicsMaterial parent=\"res://old/place/base.wphy|{baseUid}\"/>");

        Assert.Equal(2f, project.Resolve("res://p/child.wphy").Friction);
    }

    [Fact]
    public void ACycleIsRefusedWhicheverMaterialItIsReachedFrom()
    {
        using var project = new Project();
        project.Write("m/a.wphy", Doc("parent=\"res://m/b.wphy\""));
        project.Write("m/b.wphy", Doc("parent=\"res://m/c.wphy\""));
        project.Write("m/c.wphy", Doc("parent=\"res://m/a.wphy\""));
        project.Write("m/self.wphy", Doc("parent=\"res://m/self.wphy\""));
        project.Write("m/tail.wphy", Doc("parent=\"res://m/b.wphy\""));

        foreach (string name in new[] { "a", "b", "c", "self", "tail" })
        {
            ContentException error = Assert.Throws<ContentException>(() => project.Resolve($"res://m/{name}.wphy"));
            Assert.Contains("circle", error.Message, StringComparison.Ordinal);
        }

        Assert.Contains("res://m/a.wphy -> res://m/b.wphy -> res://m/c.wphy -> res://m/a.wphy", Assert.Throws<ContentException>(() => project.Resolve("res://m/a.wphy")).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ACycleThroughOddSpellingsIsStillACycle()
    {
        using var project = new Project();
        project.Write("m/a.wphy", Doc("parent=\"res://m/../m/b.wphy\""));
        project.Write("m/b.wphy", Doc("parent=\"res://m//a.wphy\""));

        Assert.Throws<ContentException>(() => project.Resolve("res://m/a.wphy"));
    }

    [Fact]
    public void TheParentChainStopsAtTheDepthLimit()
    {
        using var project = new Project();
        int depth = PhysicsMaterialAsset.MaxParentDepth;
        project.Write("m/m0.wphy", Doc("friction=\"3\""));
        for (int i = 1; i <= depth + 1; i++)
        {
            project.Write($"m/m{i}.wphy", Doc($"parent=\"res://m/m{i - 1}.wphy\""));
        }

        ResolvedPhysicsMaterial ok = project.Resolve($"res://m/m{depth}.wphy");
        Assert.Equal(depth + 1, ok.Chain.Count);
        Assert.Equal(3f, ok.Friction);

        ContentException error = Assert.Throws<ContentException>(() => project.Resolve($"res://m/m{depth + 1}.wphy"));
        Assert.Contains($"more than {depth} parents deep", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AMissingParentSaysWhichMaterialAskedForIt()
    {
        using var project = new Project();
        project.Write("m/a.wphy", Doc("parent=\"res://m/gone.wphy\""));

        ContentException error = Assert.Throws<ContentException>(() => project.Resolve("res://m/a.wphy"));

        Assert.StartsWith("res://m/a.wphy: its parent res://m/gone.wphy does not exist", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AParentThatIsNotAValidDocumentIsNamedInTheError()
    {
        using var project = new Project();
        project.Write("m/a.wphy", Doc("parent=\"res://m/b.wphy\""));
        project.Write("m/b.wphy", Doc("friction=\"99\""));

        ContentException error = Assert.Throws<ContentException>(() => project.Resolve("res://m/a.wphy"));

        Assert.Contains("b.wphy", error.Message, StringComparison.Ordinal);
        Assert.Contains("friction", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AParentThatIsAnotherKindOfFileIsRefusedWhenItIsFoundByUid()
    {
        using var project = new Project();
        project.Write("m/other.png", "x");
        project.Import();
        AssetUid png = project.Assets.UidOf("res://m/other.png");
        project.Write("m/a.wphy", Doc($"parent=\"{png}\""));

        ContentException error = Assert.Throws<ContentException>(() => project.Resolve("res://m/a.wphy"));

        Assert.Contains("not a .wphy file", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ThePathGivenToResolveMustBeValid()
    {
        using var project = new Project();

        Assert.Throws<ContentException>(() => Parse(Doc()).Resolve(project.Assets, "not a path"));
    }

    // ---- The UID, moves, the cooked pack --------------------------------------------------------------------------------------------

    private static Project WithMaterials()
    {
        var project = new Project();
        project.Write("physics/base.wphy", "<PhysicsMaterial version=\"1\" friction=\"0.9\" density=\"2400\" surface=\"stone\"/>\n");
        project.Write("ui/goblin.png", "goblin");
        project.Import();
        AssetUid baseUid = project.UidOf("physics/base.wphy");
        project.Write("physics/slick.wphy", $"<PhysicsMaterial version=\"1\" parent=\"res://physics/base.wphy|{baseUid}\" friction=\"0.1\"/>\n");
        project.Write("data/rock.wdat", "<Prop version=\"1\" name=\"Rock\" material=\"res://physics/slick.wphy\"/>\n");
        project.Import();
        return project;
    }

    [Fact]
    public void ImportGivesAMaterialItsUidInTheDocumentAndKeepsWhatWasWritten()
    {
        using Project project = WithMaterials();

        AssetUid uid = project.UidOf("physics/slick.wphy");

        Assert.False(uid.IsNone);
        Assert.Equal(uid, PhysicsMaterialAsset.Load(project.Files, "res://physics/slick.wphy").Uid);
        Assert.Equal(uid, project.Assets.UidOf("res://physics/slick.wphy"));
        Assert.StartsWith("<PhysicsMaterial version=\"1\"", project.Read("physics/slick.wphy"), StringComparison.Ordinal);
        Assert.Contains($"uid=\"{uid}\"", project.Read("physics/slick.wphy"), StringComparison.Ordinal);
        Assert.Equal("res://physics/slick.wphy", project.Assets.Resolve(AssetRef.FromUid(uid)));
    }

    [Fact]
    public void TheUidIsKeptWhenAnExistingOneIsInTheDocument()
    {
        using var project = new Project();
        project.Write("p/a.wphy", Example);

        project.Import();

        Assert.Equal(AssetUid.Parse("uid://4k2m9x7q1w3ze"), project.UidOf("p/a.wphy"));
        Assert.Equal(AssetUid.Parse("uid://4k2m9x7q1w3ze"), PhysicsMaterialAsset.Load(project.Files, "res://p/a.wphy").Uid);
    }

    [Fact]
    public void FindListsTheParentReferencesOfMaterials()
    {
        using Project project = WithMaterials();

        IReadOnlyList<AssetReferenceSite> sites = AssetReferences.Find(project.Assets, project.Assets.RefOf("res://physics/base.wphy")).Where(s => s.Attribute != "uid").ToList();

        AssetReferenceSite parent = Assert.Single(sites);
        Assert.Equal(("res://physics/slick.wphy", "PhysicsMaterial", "parent"), (parent.Document, parent.Element, parent.Attribute));
    }

    [Fact]
    public void MovingAParentRewritesTheChildAndTheChainStillResolves()
    {
        using Project project = WithMaterials();
        AssetUid baseUid = project.UidOf("physics/base.wphy");

        MoveReport moved = project.Assets.Move("res://physics/base.wphy", "res://physics/common/base.wphy");

        Assert.True(moved.Applied);
        Assert.Equal(["res://physics/slick.wphy"], moved.References.Documents);
        PhysicsMaterialAsset slick = PhysicsMaterialAsset.Load(project.Files, "res://physics/slick.wphy");
        Assert.Equal(new AssetRef("res://physics/common/base.wphy", baseUid), slick.Parent);
        Assert.Equal(baseUid, project.UidOf("physics/common/base.wphy"));
        ResolvedPhysicsMaterial resolved = slick.Resolve(project.Assets, "res://physics/slick.wphy");
        Assert.Equal(["res://physics/slick.wphy", "res://physics/common/base.wphy"], resolved.Chain);
        Assert.Equal((0.1f, 2400f, "stone"), (resolved.Friction, resolved.Density, resolved.Surface));
    }

    [Fact]
    public void MovingAMaterialRewritesWhatNamesItAndKeepsItsUid()
    {
        using Project project = WithMaterials();
        AssetUid uid = project.UidOf("physics/slick.wphy");
        string before = project.Read("data/rock.wdat");

        MoveReport moved = project.Assets.Move("res://physics/slick.wphy", "res://physics/ice/slick.wphy");

        Assert.True(moved.Applied);
        Assert.Equal(uid, project.UidOf("physics/ice/slick.wphy"));
        Assert.Equal(["res://data/rock.wdat"], moved.References.Documents);
        Assert.Equal(before.Replace("res://physics/slick.wphy", "res://physics/ice/slick.wphy", StringComparison.Ordinal), project.Read("data/rock.wdat"));
    }

    [Fact]
    public void AParentMovedByHandIsFoundByItsUid()
    {
        using Project project = WithMaterials();
        Directory.CreateDirectory(Path.Combine(project.Root, "elsewhere"));
        File.Move(Path.Combine(project.Root, "physics", "base.wphy"), Path.Combine(project.Root, "elsewhere", "root.wphy"));
        project.Assets.Refresh();

        ResolvedPhysicsMaterial resolved = project.Resolve("res://physics/slick.wphy");

        Assert.Equal(["res://physics/slick.wphy", "res://elsewhere/root.wphy"], resolved.Chain);
    }

    [Fact]
    public void ACookedPackHoldsAMaterialAsBinaryXmlThatReadsBackTheSameAndResolves()
    {
        using Project project = WithMaterials();
        using var outFolder = new TempFolder();
        string output = Path.Combine(outFolder.Root, "game.wpak");

        PackReport report = GamePacker.Pack(new PackRequest { Folder = project.Root, Output = output, Cooked = true });

        using var pack = PackSource.Open(report.Parts[0]);
        var files = new VirtualFileSystem();
        files.Mount("res://", pack);
        byte[] cooked = files.ReadAllBytes("res://physics/slick.wphy");
        Assert.True(XmlBinary.IsBinary(cooked));
        Assert.Equal(4, report.CookedDocuments); // the two materials, the data record and the UID list

        PhysicsMaterialAsset fromPack = PhysicsMaterialAsset.Load(files, "res://physics/slick.wphy");
        PhysicsMaterialAsset fromFolder = PhysicsMaterialAsset.Load(project.Files, "res://physics/slick.wphy");
        Assert.Equal(fromFolder.ToXml(), fromPack.ToXml());
        Assert.Equal(project.UidOf("physics/slick.wphy"), fromPack.Uid);
        Assert.Equal(fromPack.Uid, AuthoredAssets.ReadUid(cooked));

        // The chain resolves inside the pack, where the parent is cooked too.
        ResolvedPhysicsMaterial resolved = fromPack.Resolve(new AssetDatabase(files), "res://physics/slick.wphy");
        Assert.Equal(["res://physics/slick.wphy", "res://physics/base.wphy"], resolved.Chain);
        Assert.Equal((0.1f, 0f, 2400f, "stone"), (resolved.Friction, resolved.Restitution, resolved.Density, resolved.Surface));
    }

    [Fact]
    public void AMaterialParsedFromCookedBytesIsTheOneParsedFromText()
    {
        byte[] cooked = XmlBinary.Write(XmlNode.Parse(Example));

        PhysicsMaterialAsset fromCooked = PhysicsMaterialAsset.Parse(cooked, "m.wphy");

        Assert.True(XmlBinary.IsBinary(cooked));
        Assert.Equal(Parse(Example).ToXml(), fromCooked.ToXml());
        Assert.Equal(AssetUid.Parse("uid://4k2m9x7q1w3ze"), AuthoredAssets.ReadUid(cooked));
    }
}
