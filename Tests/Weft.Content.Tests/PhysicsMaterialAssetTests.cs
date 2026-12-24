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
    [InlineData(0f, 0f, 0.001f)]
    [InlineData(10f, 1f, 100000f)]
    public void TheEndsOfEachRangeAreInIt(float friction, float restitution, float density)
    {
        PhysicsMaterialAsset asset = Parse(Doc(FormattableString.Invariant($"friction=\"{friction}\" restitution=\"{restitution}\" density=\"{density}\"")));

        Assert.Equal((friction, restitution, density), (asset.Friction, asset.Restitution, asset.Density));
    }

    [Theory]
    [InlineData("a")]
    [InlineData("wood.hollow")]
    [InlineData("Metal_Plate-2")]
    public void SurfaceNamesAreLettersDigitsAndSeparators(string name) => Assert.Equal(name, Parse(Doc($"surface=\"{name}\"")).Surface);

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
    [InlineData("restitution=\"-1\"", "restitution")]
    [InlineData("restitution=\"1.01\"", "restitution")]
    [InlineData("density=\"0\"", "density")]
    [InlineData("density=\"100001\"", "density")]
    [InlineData("surface=\"\"", "surface")]
    [InlineData("surface=\"1ice\"", "1ice")]
    [InlineData("surface=\"a/b\"", "a/b")]
    [InlineData("uid=\"uid://nope\"", "nope")]
    [InlineData("version=\"0\"", "version")]
    [InlineData("combine=\"min\"", "combine")]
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

    [Theory]
    [InlineData("parent=\"not|a|ref\"")]
    [InlineData("parent=\"res://m/other.png\"")]
    [InlineData("parent=\"\"")]
    public void AParentThatIsNotAPhysicsMaterialReferenceIsRefused(string attribute) => Assert.NotEmpty(Refusal(Doc(attribute)));

    // ---- Hostile input ------------------------------------------------------------------------------------------------------------

    [Fact]
    public void ADocumentOverTheSizeLimitIsRefusedByLoadAndByParse()
    {
        using var project = new Project();
        project.Write("big.wphy", Doc() + new string('x', PhysicsMaterialAsset.MaxBytes));
        project.Write("small.wphy", Doc("friction=\"1\""));

        Assert.Contains("larger than", Assert.Throws<ContentException>(() => PhysicsMaterialAsset.Load(project.Files, "res://big.wphy")).Message, StringComparison.Ordinal);
        Assert.Contains("larger than", Refusal(Doc() + new string(' ', PhysicsMaterialAsset.MaxBytes)), StringComparison.Ordinal);
        Assert.Equal(1f, PhysicsMaterialAsset.Load(project.Files, "res://small.wphy").Friction);
        Assert.Throws<FileNotFoundException>(() => PhysicsMaterialAsset.Load(project.Files, "res://missing.wphy"));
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
}
