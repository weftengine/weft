using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Weft.Content.Assets;
using Weft.Content.Data;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Content.Packs;
using Weft.Content.Xml;
using Weft.Core.Assets;
using Xunit;

namespace Weft.Content.Tests;

/// <summary>Typed data assets (<c>.wdat</c>): reading and writing, the schemas of the packages, the UID, references and moves, the cooked pack, hostile documents.</summary>
public class DataAssetTests
{
    /// <summary>Takes the files a record names (an image) and keeps them as they are, so that they get UIDs without any native library.</summary>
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

    private const string Schema = """
        <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
          <xs:simpleType name="Rarity">
            <xs:restriction base="xs:string">
              <xs:enumeration value="common"/>
              <xs:enumeration value="rare"/>
              <xs:enumeration value="epic"/>
            </xs:restriction>
          </xs:simpleType>
          <xs:element name="Enemy">
            <xs:complexType>
              <xs:sequence>
                <xs:element name="Drop" minOccurs="0" maxOccurs="unbounded">
                  <xs:complexType>
                    <xs:attribute name="item" type="xs:string" use="required"/>
                    <xs:attribute name="chance" type="xs:float" default="1"/>
                    <xs:attribute name="icon" type="xs:assetref"/>
                  </xs:complexType>
                </xs:element>
                <xs:element name="Cry" type="xs:assetref" minOccurs="0"/>
              </xs:sequence>
              <xs:attribute name="name" type="xs:string" use="required"/>
              <xs:attribute name="health" type="xs:int" default="10"/>
              <xs:attribute name="speed" type="xs:float"/>
              <xs:attribute name="flies" type="xs:boolean" default="false"/>
              <xs:attribute name="spawn" type="xs:vector3"/>
              <xs:attribute name="portrait" type="xs:assetref"/>
              <xs:attribute name="rarity" type="Rarity" default="common"/>
            </xs:complexType>
          </xs:element>
          <xs:element name="Gold" type="xs:int"/>
          <xs:element name="Loot">
            <xs:complexType>
              <xs:sequence>
                <xs:element name="Item" type="xs:string" minOccurs="0" maxOccurs="unbounded"/>
              </xs:sequence>
            </xs:complexType>
          </xs:element>
          <xs:element name="Tree">
            <xs:complexType>
              <xs:sequence>
                <xs:element ref="Tree" minOccurs="0" maxOccurs="unbounded"/>
              </xs:sequence>
              <xs:attribute name="leaf" type="xs:string"/>
            </xs:complexType>
          </xs:element>
        </xs:schema>
        """;

    private static readonly SchemaSet s_schemas = Schemas(Schema);

    private const string Example = """
        <Enemy version="1" uid="uid://4k2m9x7q1w3ze" name="Goblin" health="30" speed="2.5" spawn="0 1 0" portrait="res://ui/goblin.png" rarity="rare">
          <Drop item="coin" chance="0.5" icon="res://ui/coin.png"/>
          <Drop item="rusty sword"/>
          <Cry>res://audio/goblin.ogg</Cry>
        </Enemy>
        """;

    private static SchemaSet Schemas(string xsd)
    {
        var set = new SchemaSet();
        set.LoadText(xsd, "types.xsd");
        return set;
    }

    private static DataAsset Parse(string text) => DataAsset.Parse(text, "goblin.wdat", s_schemas);

    private static string Refusal(string text) => Assert.Throws<ContentException>(() => Parse(text)).Message;

    private static string Enemy(string attributes = "", string children = "") => $"<Enemy name=\"Goblin\" {attributes}>{children}</Enemy>";

    // ---- The format ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public void ItIsAnAuthoredFormatInTheTableWhoseRootIsATypeName()
    {
        AssetFormat format = AssetFormats.Data;

        Assert.Same(format, AssetFormats.Find("res://data/enemies/goblin.WDAT"));
        Assert.Equal(AssetFormKind.Authored, format.Kind);
        Assert.Null(format.RootElement);
        Assert.True(format.RootVaries);
        Assert.Null(format.SchemaResource); // the schemas are the packages'
        Assert.Equal(1, format.Version);
        Assert.Equal(CookRule.Xml, format.Cook);
        Assert.Contains(".wdat", AuthoredAssets.Extensions);
        Assert.True(AuthoredAssets.IsAuthored("res://data/goblin.wdat"));
        Assert.Equal([".wdat"], AssetFormats.ExtensionsOfType("data"));
    }

    [Fact]
    public void TheDocumentOfTheManualReadsAsItIsWritten()
    {
        DataAsset goblin = Parse(Example);

        Assert.Equal("Enemy", goblin.Type);
        Assert.Equal(AssetUid.Parse("uid://4k2m9x7q1w3ze"), goblin.Uid);
        Assert.Equal(1, goblin.Version);
        Assert.Equal(
            "{name: \"Goblin\", health: 30, speed: 2.5, flies: false, spawn: vec(0, 1, 0), portrait: \"res://ui/goblin.png\", rarity: \"rare\", "
            + "Drop: [{item: \"coin\", chance: 0.5, icon: \"res://ui/coin.png\"}, {item: \"rusty sword\", chance: 1}], Cry: \"res://audio/goblin.ogg\"}",
            goblin.Value.ToString());
    }

    [Fact]
    public void TheSchemaAndTheDocumentOfTheManualWorkTogether()
    {
        SchemaSet schemas = Schemas("""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
              <xs:element name="Enemy">
                <xs:complexType>
                  <xs:sequence>
                    <xs:element name="Drop" minOccurs="0" maxOccurs="unbounded">
                      <xs:complexType>
                        <xs:attribute name="item" type="xs:string" use="required"/>
                        <xs:attribute name="chance" type="xs:float" default="1"/>
                        <xs:attribute name="icon" type="xs:assetref"/>
                      </xs:complexType>
                    </xs:element>
                  </xs:sequence>
                  <xs:attribute name="name" type="xs:string" use="required"/>
                  <xs:attribute name="health" type="xs:int" default="10"/>
                  <xs:attribute name="spawn" type="xs:vector3"/>
                  <xs:attribute name="portrait" type="xs:assetref"/>
                </xs:complexType>
              </xs:element>
            </xs:schema>
            """);

        DataAsset goblin = DataAsset.Parse("""
            <Enemy version="1" uid="uid://4k2m9x7q1w3ze" name="Goblin" health="30" spawn="0 1 0" portrait="res://ui/goblin.png">
              <Drop item="coin" chance="0.5" icon="res://ui/coin.png"/>
              <Drop item="rusty sword"/>
            </Enemy>
            """, "goblin.wdat", schemas);

        Assert.Equal(
            "{name: \"Goblin\", health: 30, spawn: vec(0, 1, 0), portrait: \"res://ui/goblin.png\", Drop: [{item: \"coin\", chance: 0.5, icon: \"res://ui/coin.png\"}, {item: \"rusty sword\", chance: 1}]}",
            goblin.Value.ToString());
    }

    [Fact]
    public void WhatIsLeftOutTakesTheDefaultsOfTheSchemaAndTheDocumentHasNoUid()
    {
        DataAsset goblin = Parse(Enemy());

        Assert.Equal(AssetUid.None, goblin.Uid);
        Assert.Equal(1, goblin.Version);
        Assert.Equal("{name: \"Goblin\", health: 10, flies: false, rarity: \"common\"}", goblin.Value.ToString());
    }

    [Fact]
    public void TheUidAndTheVersionAreTheDocumentsAndNotSomethingTheSchemaDeclares()
    {
        // Enemy declares neither attribute and still reads with them; they are not in the record.
        DataAsset goblin = Parse(Enemy("version=\"1\" uid=\"uid://4k2m9x7q1w3ze\""));

        Assert.Null(goblin.Value["uid"]);
        Assert.Null(goblin.Value["version"]);
        Assert.False(goblin.Uid.IsNone);
        Assert.Equal(AssetUid.None, Parse(Enemy("uid=\"nonsense\"")).Uid); // an invalid UID is none, as in every authored document
    }

    [Fact]
    public void ADocumentWritesAndReadsBackTheSame()
    {
        DataAsset goblin = Parse(Example);

        DataAsset back = Parse(goblin.ToXml());

        Assert.Equal(goblin.Uid, back.Uid);
        Assert.Equal(goblin.Type, back.Type);
        Assert.Equal(goblin.Value.ToString(), back.Value.ToString());
        Assert.Equal(goblin.ToXml(), back.ToXml());
        Assert.StartsWith("<Enemy version=\"1\" uid=\"uid://4k2m9x7q1w3ze\" name=\"Goblin\"", goblin.ToXml(), StringComparison.Ordinal);
    }

    [Fact]
    public void ARecordIsMadeFromElementsWithAUid()
    {
        AssetUid uid = AssetUid.New();
        XmlNode record = XmlNode.Parse(Enemy(children: "<Drop item=\"coin\"/>"));

        DataAsset made = DataAsset.From(record, s_schemas, uid);

        Assert.Equal(uid, made.Uid);
        Assert.Equal("Enemy", made.Type);
        Assert.Contains($"uid=\"{uid}\"", made.ToXml(), StringComparison.Ordinal);
        Assert.Equal(made.Value.ToString(), Parse(made.ToXml()).Value.ToString());
        Assert.Equal(AssetUid.None, DataAsset.From(record, s_schemas).Uid);
        Assert.Throws<ContentException>(() => DataAsset.From(XmlNode.Parse("<Enemy/>"), s_schemas));
    }

    [Fact]
    public void ABomAndCommentsAreFine()
    {
        byte[] bytes = [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes("<!-- goblin -->\n" + Enemy())];

        Assert.Equal("Enemy", DataAsset.Parse(bytes, "g.wdat", s_schemas).Type);
    }

    [Fact]
    public void TheListsAndTheNestedRecordsOfTheSchemaAreKept()
    {
        DataAsset tree = DataAsset.Parse("<Tree leaf=\"a\"><Tree leaf=\"b\"><Tree leaf=\"c\"/></Tree><Tree leaf=\"d\"/></Tree>", "t.wdat", s_schemas);

        Assert.Equal("{leaf: \"a\", Tree: [{leaf: \"b\", Tree: [{leaf: \"c\"}]}, {leaf: \"d\"}]}", tree.Value.ToString());
    }

    // ---- Schemas ------------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("<Enemy/>", "name")]
    [InlineData("<Enemy name=\"a\" health=\"lots\"/>", "lots")]
    [InlineData("<Enemy name=\"a\" health=\"1.5\"/>", "1.5")]
    [InlineData("<Enemy name=\"a\" flies=\"maybe\"/>", "maybe")]
    [InlineData("<Enemy name=\"a\" spawn=\"1 2\"/>", "1 2")]
    [InlineData("<Enemy name=\"a\" rarity=\"mythic\"/>", "mythic")]
    [InlineData("<Enemy name=\"a\" colour=\"red\"/>", "colour")]
    [InlineData("<Enemy name=\"a\"><Wing/></Enemy>", "Wing")]
    [InlineData("<Enemy name=\"a\"><Drop/></Enemy>", "item")]
    [InlineData("<Enemy name=\"a\"><Drop item=\"x\" chance=\"often\"/></Enemy>", "often")]
    [InlineData("<Enemy name=\"a\" portrait=\"\"/>", "asset reference")]
    [InlineData("<Enemy name=\"a\" portrait=\"res://a.png|nonsense\"/>", "asset reference")]
    [InlineData("<Enemy name=\"a\" portrait=\"a|uid://4k2m9x7q1w3ze|b\"/>", "asset reference")]
    [InlineData("<Enemy name=\"a\"><Drop item=\"x\" icon=\"two words|\"/></Enemy>", "asset reference")]
    [InlineData("<Enemy name=\"a\"><Cry>|uid://</Cry></Enemy>", "asset reference")]
    public void TheSchemaOfTheTypeRefusesWhatItDoesNotDescribe(string text, string mention)
    {
        string message = Refusal(text);

        Assert.Contains("does not match its schema", message, StringComparison.Ordinal);
        Assert.Contains(mention, message, StringComparison.Ordinal);
        Assert.Contains("goblin.wdat", message, StringComparison.Ordinal);
    }

    [Fact]
    public void AMistakeNamesTheLineItIsOn()
    {
        string message = Refusal("<Enemy name=\"a\">\n  <Drop item=\"x\"/>\n  <Drop item=\"y\" chance=\"often\"/>\n</Enemy>");

        Assert.Contains("goblin.wdat:3:", message, StringComparison.Ordinal);
        Assert.Contains("Enemy.Drop[2].chance", message, StringComparison.Ordinal);
    }

    [Fact]
    public void ARootThatNoSchemaDeclaresIsRefused()
    {
        string message = Assert.Throws<ContentException>(() => DataAsset.Parse("<Dragon name=\"Smaug\"/>", "d.wdat", s_schemas)).Message;

        Assert.Equal("d.wdat (line 1): <Dragon> is not a type that the schemas of the packages declare.", message);
    }

    [Fact]
    public void WithNoSchemasNoTypeCanBeChecked()
    {
        Assert.Contains("no schemas are loaded", Assert.Throws<ContentException>(() => DataAsset.Parse(Enemy(), "g.wdat", null)).Message, StringComparison.Ordinal);
        Assert.Throws<ContentException>(() => DataAsset.Parse(Enemy(), "g.wdat", new SchemaSet()));
    }

    [Fact]
    public void ATypeThatIsNotARecordIsNotADataAsset()
    {
        string single = Assert.Throws<ContentException>(() => DataAsset.Parse("<Gold>5</Gold>", "g.wdat", s_schemas)).Message;
        string list = Assert.Throws<ContentException>(() => DataAsset.Parse("<Loot><Item>a</Item><Item>b</Item></Loot>", "l.wdat", s_schemas)).Message;

        Assert.Contains("a single value", single, StringComparison.Ordinal);
        Assert.Contains("a list", list, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("<Scene/>", "not a type")]
    [InlineData("<Enemy name=\"a\" version=\"2\"/>", "version 2")]
    [InlineData("<Enemy name=\"a\" version=\"x\"/>", "not a number")]
    public void TheVersionOfTheDocumentIsChecked(string text, string mention)
    {
        Assert.Contains(mention, Assert.Throws<ContentException>(() => DataAsset.Parse(text, "g.wdat", s_schemas)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ANotWellFormedDocumentIsAContentError()
    {
        Assert.IsAssignableFrom<ContentException>(Assert.Throws<XmlParseException>(() => Parse("<Enemy name=\"a\">")));
    }

    [Fact]
    public void AnAssetRefTypeKeepsTheReferenceAsTheTextAndAcceptsEveryForm()
    {
        foreach (string reference in new[] { "res://ui/a.png", "uid://4k2m9x7q1w3ze", "res://ui/a.png|uid://4k2m9x7q1w3ze", "mod://base/a.png", "a/b.png" })
        {
            DataAsset goblin = Parse(Enemy($"portrait=\"{reference}\""));

            Assert.Equal(reference, ((DefText)goblin.Value["portrait"]!).Value);
        }
    }

    [Fact]
    public void TheDefinitionsCheckAnAssetRefTypeToo()
    {
        SchemaSet set = Schemas("<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\"><xs:element name=\"Icon\"><xs:complexType><xs:attribute name=\"ref\" type=\"xs:assetref\"/></xs:complexType></xs:element></xs:schema>");

        Assert.False(set.Decode(XmlNode.Parse("<Icon ref=\"res://a.png|\"/>")).Problems.Count == 0);
        Assert.True(set.Decode(XmlNode.Parse("<Icon ref=\"res://a.png\"/>")).Problems.Count == 0);
    }

    [Fact]
    public void ADefinitionDatabaseKeepsTheSchemasItWasLoadedWith()
    {
        using var project = new Project();
        project.Write("data/a.xml", "<Gold id=\"a\">5</Gold>");
        project.Write("types/types.xsd", Schema);
        var folders = new[] { new DefFolder("game", "res://data") };

        Assert.Same(s_schemas, DefDatabase.Load(project.Files, folders, s_schemas).Schemas);
        Assert.Null(DefDatabase.Load(project.Files, folders).Schemas);
    }

    // ---- Hostile input ------------------------------------------------------------------------------------------------------------

    [Fact]
    public void ADocumentOverTheSizeLimitIsRefusedBeforeItIsParsed()
    {
        string text = Enemy() + new string(' ', DataAsset.MaxBytes);

        Assert.Contains("larger than", Refusal(text), StringComparison.Ordinal);
        Assert.Contains("larger than", Assert.Throws<ContentException>(() => DataAsset.Parse(Encoding.UTF8.GetBytes(text).AsSpan(), "g.wdat", s_schemas)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LoadNeverReadsMoreThanTheLimit()
    {
        using var project = new Project();
        project.Write("big.wdat", Enemy() + new string('x', DataAsset.MaxBytes));
        project.Write("small.wdat", Enemy());

        Assert.Contains("larger than", Assert.Throws<ContentException>(() => DataAsset.Load(project.Files, "res://big.wdat", s_schemas)).Message, StringComparison.Ordinal);
        Assert.Equal("Enemy", DataAsset.Load(project.Files, "res://small.wdat", s_schemas).Type);
        Assert.Throws<FileNotFoundException>(() => DataAsset.Load(project.Files, "res://missing.wdat", s_schemas));
    }

    [Fact]
    public void TooManyElementsAreRefused()
    {
        string many = string.Concat(Enumerable.Repeat("<Drop item=\"x\"/>", DataAsset.MaxElements));

        Assert.Contains("more than the 10000 elements", Refusal(Enemy(children: many)), StringComparison.Ordinal);
        string full = string.Concat(Enumerable.Repeat("<Drop item=\"x\"/>", DataAsset.MaxElements - 1));
        Assert.Equal(DataAsset.MaxElements - 1, ((DefList)Parse(Enemy(children: full)).Value["Drop"]!).Items.Count);
    }

    [Fact]
    public void ElementsNestedTooDeepAreRefusedAndTheLimitItselfIsFine()
    {
        string Nest(int depth) => string.Concat(Enumerable.Repeat("<Tree>", depth)) + string.Concat(Enumerable.Repeat("</Tree>", depth));

        Assert.Equal("Tree", DataAsset.Parse(Nest(DataAsset.MaxDepth), "t.wdat", s_schemas).Type);
        Assert.Contains("nested more than the 16 levels", Assert.Throws<ContentException>(() => DataAsset.Parse(Nest(DataAsset.MaxDepth + 1), "t.wdat", s_schemas)).Message, StringComparison.Ordinal);
        Assert.IsAssignableFrom<ContentException>(Record.Exception(() => DataAsset.Parse(Nest(500), "t.wdat", s_schemas)));
    }

    [Fact]
    public void ADoctypeAndGarbageAreContentErrorsNotCrashes()
    {
        byte[] cooked = XmlBinary.Write(XmlNode.Parse(Enemy()));

        Assert.IsAssignableFrom<ContentException>(Record.Exception(() => Parse("<!DOCTYPE Enemy [<!ENTITY x \"y\">]><Enemy name=\"&x;\"/>")));
        Assert.IsAssignableFrom<ContentException>(Record.Exception(() => DataAsset.Parse(cooked.AsSpan(0, cooked.Length - 3), "g.wdat", s_schemas)));
        Assert.IsAssignableFrom<ContentException>(Record.Exception(() => DataAsset.Parse([0xFF, 0xFE, 0x00, 0x01], "g.wdat", s_schemas)));
        Assert.IsAssignableFrom<ContentException>(Record.Exception(() => DataAsset.Parse([], "g.wdat", s_schemas)));
    }

    [Fact]
    public void APatternThatNeverEndsInASchemaIsBoundedByItsTimeout()
    {
        SchemaSet slow = Schemas("""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
              <xs:element name="Slow">
                <xs:complexType>
                  <xs:attribute name="a">
                    <xs:simpleType><xs:restriction base="xs:string"><xs:pattern value="(a+)+b"/></xs:restriction></xs:simpleType>
                  </xs:attribute>
                </xs:complexType>
              </xs:element>
            </xs:schema>
            """);

        ContentException error = Assert.Throws<ContentException>(() => DataAsset.Parse($"<Slow a=\"{new string('a', 40)}\"/>", "s.wdat", slow));

        Assert.Contains("does not match", error.Message, StringComparison.Ordinal);
    }

    // ---- The UID, references, moves -----------------------------------------------------------------------------------------------

    private static Project WithGoblin()
    {
        var project = new Project();
        project.Write("ui/goblin.png", "goblin");
        project.Write("ui/coin.png", "coin");
        project.Write("data/goblin.wdat", "<Enemy version=\"1\" name=\"Goblin\" portrait=\"res://ui/goblin.png\">\n  <Drop item=\"coin\" icon=\"res://ui/coin.png\"/>\n  <Cry>res://ui/goblin.png</Cry>\n</Enemy>\n");
        project.Import();
        AssetUid goblin = project.Assets.UidOf("res://ui/goblin.png");
        AssetUid coin = project.Assets.UidOf("res://ui/coin.png");
        project.Write("data/goblin.wdat", project.Read("data/goblin.wdat").Replace("portrait=\"res://ui/goblin.png\"", $"portrait=\"res://ui/goblin.png|{goblin}\"", StringComparison.Ordinal).Replace("icon=\"res://ui/coin.png\"", $"icon=\"res://ui/coin.png|{coin}\"", StringComparison.Ordinal));
        return project;
    }

    [Fact]
    public void ImportGivesADataAssetItsUidInTheDocumentAndKeepsWhatWasWritten()
    {
        using Project project = WithGoblin();

        AssetUid uid = project.UidOf("data/goblin.wdat");

        Assert.False(uid.IsNone);
        Assert.Equal(uid, DataAsset.Load(project.Files, "res://data/goblin.wdat", s_schemas).Uid);
        Assert.Equal(uid, project.Assets.UidOf("res://data/goblin.wdat"));
        Assert.StartsWith("<Enemy version=\"1\"", project.Read("data/goblin.wdat"), StringComparison.Ordinal);
        Assert.Contains($"uid=\"{uid}\"", project.Read("data/goblin.wdat"), StringComparison.Ordinal);
        Assert.Equal(uid, project.Assets.Resolve(AssetRef.FromUid(uid)) is { } path ? project.Assets.UidOf(path) : AssetUid.None);
    }

    [Fact]
    public void TheUidStaysWhenTheFileIsImportedAgainOrMoved()
    {
        using Project project = WithGoblin();
        AssetUid uid = project.UidOf("data/goblin.wdat");

        project.Import();
        MoveReport moved = project.Assets.Move("res://data/goblin.wdat", "res://data/enemies/goblin.wdat");

        Assert.True(moved.Applied);
        Assert.Equal(uid, project.UidOf("data/enemies/goblin.wdat"));
        Assert.Equal("res://data/enemies/goblin.wdat", project.Assets.Resolve(AssetRef.FromUid(uid)));
    }

    [Fact]
    public void FindListsTheAttributeReferencesOfDataAssets()
    {
        using Project project = WithGoblin();

        IReadOnlyList<AssetReferenceSite> portrait = AssetReferences.Find(project.Assets, project.Assets.RefOf("res://ui/goblin.png")).ToList();
        IReadOnlyList<AssetReferenceSite> icon = AssetReferences.Find(project.Assets, project.Assets.RefOf("res://ui/coin.png")).ToList();

        AssetReferenceSite site = Assert.Single(portrait);
        Assert.Equal(("res://data/goblin.wdat", "Enemy", "portrait"), (site.Document, site.Element, site.Attribute));
        AssetReferenceSite drop = Assert.Single(icon);
        Assert.Equal(("res://data/goblin.wdat", "Drop", "icon"), (drop.Document, drop.Element, drop.Attribute));
    }

    [Fact]
    public void MovingAnAssetRewritesTheReferencesInDataAssetsAndKeepsTheUid()
    {
        using Project project = WithGoblin();
        string before = project.Read("data/goblin.wdat");
        AssetUid goblin = project.Assets.UidOf("res://ui/goblin.png");
        AssetUid coin = project.Assets.UidOf("res://ui/coin.png");

        MoveReport moved = project.Assets.Move("res://ui/goblin.png", "res://ui/portraits/goblin.png");
        project.Assets.Move("res://ui/coin.png", "res://ui/items/coin.png");

        Assert.True(moved.Applied);
        Assert.Equal(["res://data/goblin.wdat"], moved.References.Documents);
        DataAsset after = DataAsset.Load(project.Files, "res://data/goblin.wdat", s_schemas);
        Assert.Equal($"res://ui/portraits/goblin.png|{goblin}", ((DefText)after.Value["portrait"]!).Value);
        Assert.Equal($"res://ui/items/coin.png|{coin}", ((DefText)((DefRecord)((DefList)after.Value["Drop"]!).Items[0])["icon"]!).Value);
        Assert.Equal(project.UidOf("data/goblin.wdat"), after.Uid);

        // Only the paths of the references changed: the text of an element is not a reference the rewrite edits (it is reported), and the rest is as it was.
        string text = project.Read("data/goblin.wdat");
        Assert.Contains("<Cry>res://ui/goblin.png</Cry>", text, StringComparison.Ordinal);
        Assert.Equal(before.Replace("res://ui/goblin.png|", "res://ui/portraits/goblin.png|", StringComparison.Ordinal).Replace("res://ui/coin.png|", "res://ui/items/coin.png|", StringComparison.Ordinal), text);
        Assert.Contains(moved.Warnings, w => w.Contains("<Cry>", StringComparison.Ordinal));
    }

    [Fact]
    public void AReferenceByUidAloneFollowsAFileThatMovedByHand()
    {
        using Project project = WithGoblin();
        AssetUid goblin = project.Assets.UidOf("res://ui/goblin.png");
        project.Write("data/other.wdat", $"<Enemy name=\"Other\" portrait=\"{goblin}\"/>");
        project.Import();
        Directory.CreateDirectory(Path.Combine(project.Root, "elsewhere"));
        File.Move(Path.Combine(project.Root, "ui", "goblin.png"), Path.Combine(project.Root, "elsewhere", "g.png"));
        File.Move(Path.Combine(project.Root, "ui", "goblin.png.wimp"), Path.Combine(project.Root, "elsewhere", "g.png.wimp"));
        project.Assets.Refresh();

        DataAsset other = DataAsset.Load(project.Files, "res://data/other.wdat", s_schemas);

        Assert.True(AssetRef.TryParse(((DefText)other.Value["portrait"]!).Value, out AssetRef reference));
        Assert.Equal("res://elsewhere/g.png", project.Assets.Resolve(reference));
    }

    // ---- Cooked packs -------------------------------------------------------------------------------------------------------------

    [Fact]
    public void ACookedPackHoldsADataAssetAsBinaryXmlThatReadsBackTheSame()
    {
        using Project project = WithGoblin();
        project.Import();
        using var outFolder = new TempFolder();
        string output = Path.Combine(outFolder.Root, "game.wpak");

        PackReport report = GamePacker.Pack(new PackRequest { Folder = project.Root, Output = output, Cooked = true });

        using var pack = PackSource.Open(report.Parts[0]);
        var files = new VirtualFileSystem();
        files.Mount("res://", pack);
        byte[] cooked = files.ReadAllBytes("res://data/goblin.wdat");
        Assert.True(XmlBinary.IsBinary(cooked));
        Assert.Equal(2, report.CookedDocuments); // the data asset and the UID list

        DataAsset fromPack = DataAsset.Load(files, "res://data/goblin.wdat", s_schemas);
        DataAsset fromFolder = DataAsset.Load(project.Files, "res://data/goblin.wdat", s_schemas);
        Assert.Equal(fromFolder.ToXml(), fromPack.ToXml());
        Assert.Equal(fromFolder.Value.ToString(), fromPack.Value.ToString());
        Assert.Equal(project.UidOf("data/goblin.wdat"), fromPack.Uid);
        Assert.Equal(fromPack.Uid, AuthoredAssets.ReadUid(cooked));
    }

    [Fact]
    public void ADataAssetParsedFromCookedBytesIsTheOneParsedFromText()
    {
        byte[] cooked = XmlBinary.Write(XmlNode.Parse(Example));

        DataAsset fromCooked = DataAsset.Parse(cooked, "g.wdat", s_schemas);

        Assert.True(XmlBinary.IsBinary(cooked));
        Assert.Equal(Parse(Example).Value.ToString(), fromCooked.Value.ToString());
        Assert.Equal(Parse(Example).ToXml(), fromCooked.ToXml());
        Assert.Equal(AssetUid.Parse("uid://4k2m9x7q1w3ze"), AuthoredAssets.ReadUid(cooked));
        Assert.Equal(AssetUid.Parse("uid://4k2m9x7q1w3ze"), fromCooked.Uid);
    }

    [Fact]
    public void ACookedDocumentIsCheckedAgainstTheSchemaToo()
    {
        byte[] cooked = XmlBinary.Write(XmlNode.Parse("<Enemy name=\"a\" health=\"lots\"/>"));

        Assert.Contains("lots", Assert.Throws<ContentException>(() => DataAsset.Parse(cooked, "g.wdat", s_schemas)).Message, StringComparison.Ordinal);
    }
}
