using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Graphs;
using Weft.Content.Import;
using Weft.Content.Packs;
using Weft.Content.Xml;
using Weft.Core.Assets;
using Xunit;

namespace Weft.Content.Tests;

/// <summary>Node graph documents (<c>.vshd</c> visual shaders and <c>.wagh</c> animation graphs, one layout): reading and writing, the schema, each rule of validation, cycles, hostile input, a fuzz of valid documents, the UID, moves and the cooked pack.</summary>
public class GraphDocumentTests
{
    /// <summary>Keeps the images a graph names as they are, so that the project has an import (and a cooked pack has its index) without any native library.</summary>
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

    // Test sources may be checked out with CRLF endings; the writer's own line ends are always LF.
    private static string Lf(string text) => text.ReplaceLineEndings("\n");

    // The document of the manual, in the form the writer gives it.
    private static readonly string s_example = Lf("""
        <VisualShader version="1" uid="uid://4k2m9x7q1w3ze">
          <Node id="1" type="texture.sample" x="-240" y="40">
            <Pin name="uv" direction="in" type="vec2"/>
            <Pin name="color" direction="out" type="vec4"/>
            <Ref name="texture" ref="res://textures/rock.png"/>
            <Property name="srgb" value="true"/>
          </Node>
          <Node id="2" type="math.multiply" x="0" y="0">
            <Pin name="a" direction="in" type="vec4"/>
            <Pin name="b" direction="in" type="vec4"/>
            <Pin name="result" direction="out" type="vec4"/>
            <Property name="tint" value="1 0.9 0.8 1"/>
          </Node>
          <Node id="output" type="material.output" x="260" y="0">
            <Pin name="base_color" direction="in" type="vec4"/>
          </Node>
          <Link from="1" fromPin="color" to="2" toPin="a"/>
          <Link from="2" fromPin="result" to="output" toPin="base_color"/>
          <Comment x="-260" y="-120" width="240" height="60" text="Tint the rock&#10;before it is shown"/>
          <Group title="Albedo" x="-280" y="-20" width="620" height="200"/>
        </VisualShader>

        """);

    private static GraphDocument Parse(string text) => GraphDocument.Parse(text, "g.vshd", AssetFormats.VisualShader);

    private static string Refusal(string text) => Assert.Throws<ContentException>(() => Parse(text)).Message;

    private static string Doc(string body = "", string attributes = "") => $"<VisualShader{(attributes.Length > 0 ? " " + attributes : "")}>{body}</VisualShader>";

    // A node with an input pin "in", an output pin "out" and nothing else.
    private static string Node(string id, string pins = "<Pin name=\"in\" direction=\"in\"/><Pin name=\"out\" direction=\"out\"/>") => $"<Node id=\"{id}\" type=\"t\">{pins}</Node>";

    private static string Link(string from, string to, string fromPin = "out", string toPin = "in") => $"<Link from=\"{from}\" fromPin=\"{fromPin}\" to=\"{to}\" toPin=\"{toPin}\"/>";

    // ---- The format ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public void BothGraphFormatsAreAuthoredFormatsInTheTableWithOneSchemaEmbedded()
    {
        AssetFormat shader = AssetFormats.VisualShader;
        AssetFormat animation = AssetFormats.AnimationGraph;

        Assert.Same(shader, AssetFormats.Find("res://graphs/lit.VSHD"));
        Assert.Same(animation, AssetFormats.Find("res://graphs/walk.WAGH"));
        Assert.Equal((".vshd", ".wagh"), (shader.Extension, animation.Extension));
        Assert.Equal(("Visual shader", "Animation graph"), (shader.Label, animation.Label));
        Assert.Equal(("VisualShader", "AnimationGraph"), (shader.RootElement, animation.RootElement));
        Assert.All(new[] { shader, animation }, f =>
        {
            Assert.Equal(AssetFormKind.Authored, f.Kind);
            Assert.Equal(1, f.Version);
            Assert.Equal(CookRule.Xml, f.Cook);
            Assert.Equal("Graphs/graph.xsd", f.SchemaResource);
            Assert.True(GraphDocument.IsGraphFormat(f));
        });
        Assert.False(GraphDocument.IsGraphFormat(AssetFormats.Scene));
        Assert.Equal(("visualshader", "animationgraph"), (shader.AssetType, animation.AssetType));
        Assert.Equal([".vshd"], AssetFormats.ExtensionsOfType("visualshader"));
        Assert.Equal([".wagh"], AssetFormats.ExtensionsOfType("animationgraph"));
        Assert.Contains(".vshd", AuthoredAssets.Extensions);
        Assert.Contains(".wagh", AuthoredAssets.Extensions);
        Assert.True(AuthoredAssets.IsAuthored("res://graphs/lit.vshd"));
        using Stream? schema = typeof(GraphDocument).Assembly.GetManifestResourceStream(shader.SchemaResource!);
        Assert.NotNull(schema);
    }

    [Fact]
    public void TheDocumentOfTheManualReadsAsItIsWritten()
    {
        GraphDocument graph = Parse(s_example);

        Assert.Equal(AssetUid.Parse("uid://4k2m9x7q1w3ze"), graph.Uid);
        Assert.Equal(1, graph.Version);
        Assert.Equal(AssetFormats.VisualShader, graph.Format);
        Assert.Equal(1, graph.InputLinks);
        Assert.Equal(["1", "2", "output"], graph.Nodes.Select(n => n.Id));

        GraphNode texture = graph.Nodes[0];
        Assert.Equal(("texture.sample", -240f, 40f), (texture.Type, texture.X, texture.Y));
        Assert.Equal([new GraphPin("uv", GraphPinDirection.In, "vec2"), new GraphPin("color", GraphPinDirection.Out, "vec4")], texture.Pins);
        GraphProperty rock = texture.Properties[0];
        Assert.True(rock.IsRef);
        Assert.Equal(new AssetRef("res://textures/rock.png", AssetUid.None), rock.Ref);
        Assert.Equal(("srgb", "true", false), (texture.Properties[1].Name, texture.Properties[1].Value, texture.Properties[1].IsRef));
        Assert.Equal("1 0.9 0.8 1", graph.Nodes[1].FindProperty("tint")!.Value);
        Assert.Same(graph.Nodes[2], graph.FindNode("output"));
        Assert.Null(graph.FindNode("nothing"));
        Assert.Equal([new GraphLink("1", "color", "2", "a"), new GraphLink("2", "result", "output", "base_color")], graph.Links);
        Assert.Equal(new GraphComment(-260, -120, 240, 60, "Tint the rock\nbefore it is shown"), graph.Comments.Single());
        Assert.Equal(new GraphGroup("Albedo", -280, -20, 620, 200), graph.Groups.Single());
        Assert.False(graph.HasCycle());
        graph.Validate();
    }

    [Fact]
    public void TheDocumentOfTheManualIsWrittenBackExactly()
    {
        Assert.Equal(s_example, Parse(s_example).ToXml());
    }

    [Fact]
    public void WhatIsLeftOutTakesItsDefault()
    {
        GraphDocument graph = Parse(Doc("<Node id=\"7\" type=\"t\"/>"));

        Assert.True(graph.Uid.IsNone);
        Assert.Equal(1, graph.Version);
        Assert.Equal(1, graph.InputLinks);
        GraphNode node = graph.Nodes.Single();
        Assert.Equal((0f, 0f), (node.X, node.Y));
        Assert.Empty(node.Pins);
        Assert.Empty(node.Properties);
        Assert.Empty(graph.Links);
        Assert.Empty(graph.Comments);
        Assert.Empty(graph.Groups);
        Assert.Equal("", new GraphPin("a", GraphPinDirection.In).Type);
    }

    [Fact]
    public void AnEmptyGraphIsFine()
    {
        GraphDocument graph = Parse(Doc());

        Assert.Empty(graph.Nodes);
        Assert.False(graph.HasCycle());
        Assert.Equal("<VisualShader version=\"1\"/>\n", graph.ToXml());
    }

    [Fact]
    public void ABomAndCommentsAreFine()
    {
        string text = "\uFEFF<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<!-- sticky -->\n<VisualShader><!-- none --><Node id=\"a\" type=\"t\"/></VisualShader>\n";

        Assert.Equal("a", Parse(text).Nodes.Single().Id);
        Assert.Equal("a", GraphDocument.Parse(Encoding.UTF8.GetBytes(text), "g.vshd", AssetFormats.VisualShader).Nodes.Single().Id);
    }

    [Fact]
    public void TheRootElementIsTheFormatsAndTheCallerSaysWhichFormatItReads()
    {
        string shader = "<VisualShader><Node id=\"a\" type=\"t\"/></VisualShader>";
        string animation = "<AnimationGraph><Node id=\"a\" type=\"t\"/></AnimationGraph>";

        GraphDocument asShader = GraphDocument.Parse(shader, "g.vshd", AssetFormats.VisualShader);
        GraphDocument asAnimation = GraphDocument.Parse(animation, "g.wagh", AssetFormats.AnimationGraph);

        Assert.Equal(AssetFormats.VisualShader, asShader.Format);
        Assert.Equal(AssetFormats.AnimationGraph, asAnimation.Format);
        Assert.StartsWith("<VisualShader", asShader.ToXml(), StringComparison.Ordinal);
        Assert.StartsWith("<AnimationGraph", asAnimation.ToXml(), StringComparison.Ordinal);
        Assert.Equal(["a"], asAnimation.Nodes.Select(n => n.Id));   // one layout for both

        // Each format reads its own root and no other: what a file is does not depend on a name inside it.
        Assert.Contains("is not a visual shader", Assert.Throws<ContentException>(() => GraphDocument.Parse(animation, "g.vshd", AssetFormats.VisualShader)).Message, StringComparison.Ordinal);
        Assert.Contains("is not an animation graph", Assert.Throws<ContentException>(() => GraphDocument.Parse(shader, "g.wagh", AssetFormats.AnimationGraph)).Message, StringComparison.Ordinal);
        Assert.Contains("is not a visual shader", Assert.Throws<ContentException>(() => GraphDocument.Parse("<Graph kind=\"material\"/>", "g.vshd", AssetFormats.VisualShader)).Message, StringComparison.Ordinal);   // the old root is nothing
        Assert.Throws<ArgumentException>(() => GraphDocument.Parse(shader, "g.wscn", AssetFormats.Scene));
    }

    [Fact]
    public void LoadingTakesTheFormatFromTheExtension()
    {
        using var project = new Project();
        project.Write("a.vshd", "<VisualShader/>");
        project.Write("b.wagh", "<AnimationGraph/>");
        project.Write("c.vshd", "<AnimationGraph/>");
        project.Write("d.xml", "<VisualShader/>");

        Assert.Equal(AssetFormats.VisualShader, GraphDocument.Load(project.Files, "res://a.vshd").Format);
        Assert.Equal(AssetFormats.AnimationGraph, GraphDocument.Load(project.Files, "res://b.wagh").Format);
        Assert.Equal(AssetFormats.VisualShader, GraphDocument.FormatOf("res://graphs/LIT.VSHD"));   // not case-sensitive
        Assert.Contains("is not a visual shader", Assert.Throws<ContentException>(() => GraphDocument.Load(project.Files, "res://c.vshd")).Message, StringComparison.Ordinal);   // the extension decides, and the root has to agree
        Assert.Contains("not a node graph", Assert.Throws<ContentException>(() => GraphDocument.Load(project.Files, "res://d.xml")).Message, StringComparison.Ordinal);
        Assert.Contains("not a node graph", Assert.Throws<ContentException>(() => GraphDocument.Load(project.Files, "res://a.wscn")).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void KindIsNoAttributeAnyMore() =>
        Assert.Contains("kind", Refusal(Doc(attributes: "kind=\"material\"")), StringComparison.Ordinal);

    [Theory]
    [InlineData("7")]
    [InlineData("0042")]
    [InlineData("base_color")]
    [InlineData("n.3-b")]
    [InlineData("_x")]
    public void ANodeIdIsAnIntegerOrAName(string id) => Assert.Equal(id, Parse(Doc($"<Node id=\"{id}\" type=\"t\"/>")).Nodes.Single().Id);

    // ---- Writing ------------------------------------------------------------------------------------------------------------------

    private static GraphDocument Everything() => new()
    {
        Uid = AssetUid.Parse("uid://4k2m9x7q1w3ze"),
        Format = AssetFormats.AnimationGraph,
        InputLinks = 3,
        Nodes =
        [
            new GraphNode("a", "src", 1.5f, -2.25f, [new GraphPin("o", GraphPinDirection.Out, "float"), new GraphPin("o", GraphPinDirection.In)], [GraphProperty.Text("name", "x & <y> \"z\"\n\ttab "), GraphProperty.Asset("clip", new AssetRef("res://a/c.wcur", AssetUid.Parse("uid://4k2m9x7q1w3zg"))), GraphProperty.Text("empty", "")]),
            new GraphNode("b", "dst", 0.1f, 1e-5f, [new GraphPin("i", GraphPinDirection.In, "float", 5), new GraphPin("j", GraphPinDirection.In)], []),
        ],
        Links = [new GraphLink("a", "o", "b", "i"), new GraphLink("a", "o", "b", "j")],
        Comments = [new GraphComment(0, 0, 10, 20, "line one\r\nline two  "), new GraphComment(3, 4, 5, 6, "")],
        Groups = [new GraphGroup("Frame \"1\"", -5, -6, 700, 800)],
    };

    [Fact]
    public void ADocumentWritesAndReadsBackTheSame()
    {
        GraphDocument original = Everything();
        original.Validate();

        string xml = original.ToXml();
        GraphDocument back = GraphDocument.Parse(xml, "g.wagh", AssetFormats.AnimationGraph);

        Assert.Equal(original.Uid, back.Uid);
        Assert.Equal((AssetFormats.AnimationGraph, 3), (back.Format, back.InputLinks));
        Assert.Equal(original.Nodes.Select(n => (n.Id, n.Type, n.X, n.Y)), back.Nodes.Select(n => (n.Id, n.Type, n.X, n.Y)));
        Assert.Equal(original.Nodes.SelectMany(n => n.Pins), back.Nodes.SelectMany(n => n.Pins));
        Assert.Equal(original.Nodes.SelectMany(n => n.Properties).Select(p => (p.Name, p.Value, p.IsRef, p.Ref)), back.Nodes.SelectMany(n => n.Properties).Select(p => (p.Name, p.Value, p.IsRef, p.Ref)));
        Assert.Equal(original.Links, back.Links);
        Assert.Equal(original.Comments, back.Comments);
        Assert.Equal(original.Groups, back.Groups);
        Assert.Equal(xml, back.ToXml());
        Assert.StartsWith("<AnimationGraph version=\"1\" uid=\"uid://4k2m9x7q1w3ze\" inputLinks=\"3\">", xml, StringComparison.Ordinal);
    }

    [Fact]
    public void WhatIsNotSetIsNotWritten()
    {
        string xml = new GraphDocument { Format = AssetFormats.VisualShader, Nodes = [new GraphNode("1", "t", 2, 3, [new GraphPin("p", GraphPinDirection.In)], [])] }.ToXml();

        Assert.DoesNotContain("uid", xml, StringComparison.Ordinal);
        Assert.DoesNotContain("inputLinks", xml, StringComparison.Ordinal);
        Assert.DoesNotContain("links=", xml, StringComparison.Ordinal);
        Assert.DoesNotContain("type=\"\"", xml, StringComparison.Ordinal);
        Assert.Contains("<Pin name=\"p\" direction=\"in\"/>", xml, StringComparison.Ordinal);
    }

    [Fact]
    public void ReadingAndWritingKeepsTheOrderOfEverythingAndSettlesAfterOneSave()
    {
        // Properties before pins, a reference between two texts, a missing position and an explicit default: the writer's form is pins first, the same order inside each list and every position written.
        string text = Doc(
            "<Node id=\"z\" type=\"t\"><Property name=\"b\" value=\"2\"/><Ref name=\"m\" ref=\"res://m.png\"/><Property name=\"a\" value=\"1\"/><Pin name=\"y\" direction=\"out\"/><Pin name=\"x\" direction=\"in\"/></Node>"
            + "<Node id=\"a\" type=\"t\" y=\"5\"><Pin name=\"x\" direction=\"in\"/></Node><Node id=\"m\" type=\"t\"/>"
            + Link("z", "a", "y", "x"),
            "inputLinks=\"1\"");

        GraphDocument first = Parse(text);
        string written = first.ToXml();
        GraphDocument second = Parse(written);

        Assert.Equal(["z", "a", "m"], first.Nodes.Select(n => n.Id));
        Assert.Equal(["b", "m", "a"], first.Nodes[0].Properties.Select(p => p.Name));
        Assert.Equal(["y", "x"], first.Nodes[0].Pins.Select(p => p.Name));
        Assert.Equal(written, second.ToXml());
        Assert.True(written.IndexOf("<Pin name=\"y\"", StringComparison.Ordinal) < written.IndexOf("<Property name=\"b\"", StringComparison.Ordinal));
        Assert.Contains("<Node id=\"a\" type=\"t\" x=\"0\" y=\"5\">", written, StringComparison.Ordinal);
        Assert.DoesNotContain("inputLinks", written, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(0.1f)]
    [InlineData(1e-5f)]
    [InlineData(123456.78f)]
    [InlineData(-999999.9f)]
    [InlineData(1_000_000f)]
    public void PositionsComeBackExactly(float value)
    {
        GraphDocument graph = Parse(new GraphDocument { Format = AssetFormats.VisualShader, Nodes = [new GraphNode("n", "t", value, -value)] }.ToXml());

        Assert.Equal(BitConverter.SingleToInt32Bits(value), BitConverter.SingleToInt32Bits(graph.Nodes[0].X));
        Assert.Equal(BitConverter.SingleToInt32Bits(-value), BitConverter.SingleToInt32Bits(graph.Nodes[0].Y));
    }

    [Fact]
    public void ANegativeZeroPositionComesBackAsOne() =>
        Assert.Equal(BitConverter.SingleToInt32Bits(-0f), BitConverter.SingleToInt32Bits(Parse(new GraphDocument { Format = AssetFormats.VisualShader, Nodes = [new GraphNode("n", "t", -0f, 0)] }.ToXml()).Nodes[0].X));

    [Fact]
    public void TextsKeepEveryCharacterThroughTextAndCookedForm()
    {
        string tricky = "  a & b < c > d \"q\" 'r'\r\n\ttab\nline é 日本 \U0001F600  ";
        var original = new GraphDocument
        {
            Format = AssetFormats.VisualShader,
            Nodes = [new GraphNode("n", "t", 0, 0, [], [GraphProperty.Text("v", tricky)])],
            Comments = [new GraphComment(0, 0, 1, 1, tricky)],
            Groups = [new GraphGroup(tricky, 0, 0, 1, 1)],
        };

        foreach (GraphDocument back in new[] { Parse(original.ToXml()), GraphDocument.Parse(XmlBinary.Write(original.ToNode()), "g.vshd", AssetFormats.VisualShader) })
        {
            Assert.Equal(tricky, back.Nodes[0].Properties[0].Value);
            Assert.Equal(tricky, back.Comments[0].Text);
            Assert.Equal(tricky, back.Groups[0].Title);
        }
    }

    // ---- The schema ---------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("", "inputLinks=\"0\"", "inputLinks")]
    [InlineData("", "inputLinks=\"1025\"", "inputLinks")]
    [InlineData("", "inputLinks=\"many\"", "many")]
    [InlineData("", "uid=\"uid://nope\"", "nope")]
    [InlineData("", "version=\"0\"", "version")]
    [InlineData("", "version=\"one\"", "one")]
    [InlineData("", "colour=\"red\"", "colour")]
    [InlineData("<Node type=\"t\"/>", "", "id")]
    [InlineData("<Node id=\"a\"/>", "", "type")]
    [InlineData("<Node id=\"\" type=\"t\"/>", "", "id")]
    [InlineData("<Node id=\"a b\" type=\"t\"/>", "", "a b")]
    [InlineData("<Node id=\"a/b\" type=\"t\"/>", "", "a/b")]
    [InlineData("<Node id=\"a\" type=\"1t\"/>", "", "1t")]
    [InlineData("<Node id=\"a\" type=\"t\" x=\"NaN\"/>", "", "NaN")]
    [InlineData("<Node id=\"a\" type=\"t\" x=\"INF\"/>", "", "INF")]
    [InlineData("<Node id=\"a\" type=\"t\" y=\"-INF\"/>", "", "INF")]
    [InlineData("<Node id=\"a\" type=\"t\" x=\"1000001\"/>", "", "x")]
    [InlineData("<Node id=\"a\" type=\"t\" y=\"-1000001\"/>", "", "y")]
    [InlineData("<Node id=\"a\" type=\"t\" x=\"1e39\"/>", "", "x")]
    [InlineData("<Node id=\"a\" type=\"t\" x=\"left\"/>", "", "left")]
    [InlineData("<Node id=\"a\" type=\"t\" colour=\"red\"/>", "", "colour")]
    [InlineData("<Node id=\"a\" type=\"t\"><Port/></Node>", "", "Port")]
    [InlineData("<Node id=\"a\" type=\"t\"><Pin direction=\"in\"/></Node>", "", "name")]
    [InlineData("<Node id=\"a\" type=\"t\"><Pin name=\"p\"/></Node>", "", "direction")]
    [InlineData("<Node id=\"a\" type=\"t\"><Pin name=\"p\" direction=\"sideways\"/></Node>", "", "sideways")]
    [InlineData("<Node id=\"a\" type=\"t\"><Pin name=\"1p\" direction=\"in\"/></Node>", "", "1p")]
    [InlineData("<Node id=\"a\" type=\"t\"><Pin name=\"p\" direction=\"in\" type=\"a b\"/></Node>", "", "a b")]
    [InlineData("<Node id=\"a\" type=\"t\"><Pin name=\"p\" direction=\"in\" links=\"0\"/></Node>", "", "links")]
    [InlineData("<Node id=\"a\" type=\"t\"><Pin name=\"p\" direction=\"in\" links=\"1025\"/></Node>", "", "links")]
    [InlineData("<Node id=\"a\" type=\"t\"><Property name=\"p\"/></Node>", "", "value")]
    [InlineData("<Node id=\"a\" type=\"t\"><Property value=\"p\"/></Node>", "", "name")]
    [InlineData("<Node id=\"a\" type=\"t\"><Property name=\"a b\" value=\"p\"/></Node>", "", "a b")]
    [InlineData("<Node id=\"a\" type=\"t\"><Ref name=\"p\"/></Node>", "", "ref")]
    [InlineData("<Node id=\"a\" type=\"t\"><Ref name=\"p\" ref=\"\"/></Node>", "", "ref")]
    [InlineData("<Link fromPin=\"o\" to=\"b\" toPin=\"i\"/>", "", "from")]
    [InlineData("<Link from=\"a\" to=\"b\" toPin=\"i\"/>", "", "fromPin")]
    [InlineData("<Link from=\"a\" fromPin=\"o\" toPin=\"i\"/>", "", "to")]
    [InlineData("<Link from=\"a\" fromPin=\"o\" to=\"b\"/>", "", "toPin")]
    [InlineData("<Link from=\"a b\" fromPin=\"o\" to=\"b\" toPin=\"i\"/>", "", "a b")]
    [InlineData("<Edge/>", "", "Edge")]
    [InlineData("<Comment y=\"0\" width=\"1\" height=\"1\" text=\"\"/>", "", "x")]
    [InlineData("<Comment x=\"0\" y=\"0\" width=\"0\" height=\"1\" text=\"\"/>", "", "width")]
    [InlineData("<Comment x=\"0\" y=\"0\" width=\"1\" height=\"-1\" text=\"\"/>", "", "height")]
    [InlineData("<Comment x=\"0\" y=\"0\" width=\"1000001\" height=\"1\" text=\"\"/>", "", "width")]
    [InlineData("<Comment x=\"0\" y=\"0\" width=\"1\" height=\"1\"/>", "", "text")]
    [InlineData("<Comment x=\"NaN\" y=\"0\" width=\"1\" height=\"1\" text=\"\"/>", "", "NaN")]
    [InlineData("<Group x=\"0\" y=\"0\" width=\"1\" height=\"1\"/>", "", "title")]
    [InlineData("<Group title=\"g\" x=\"0\" y=\"0\" width=\"1\"/>", "", "height")]
    [InlineData("<Group title=\"g\" x=\"0\" y=\"0\" width=\"1\" height=\"INF\"/>", "", "INF")]
    public void TheSchemaRefusesWhatItDoesNotDescribe(string body, string attributes, string mention)
    {
        string message = Refusal(Doc(body, attributes));

        Assert.Contains(mention, message, StringComparison.Ordinal);
        Assert.Contains("g.vshd", message, StringComparison.Ordinal);
    }

    [Fact]
    public void TextTooLongForItsLimitIsRefusedAndTheLongestIsFine()
    {
        string Property(int length) => Doc($"<Node id=\"a\" type=\"t\"><Property name=\"p\" value=\"{new string('v', length)}\"/></Node>");
        string Note(int length) => Doc($"<Comment x=\"0\" y=\"0\" width=\"1\" height=\"1\" text=\"{new string('c', length)}\"/>");
        string Title(int length) => Doc($"<Group title=\"{new string('g', length)}\" x=\"0\" y=\"0\" width=\"1\" height=\"1\"/>");

        Assert.Equal(GraphDocument.MaxValueLength, Parse(Property(GraphDocument.MaxValueLength)).Nodes[0].Properties[0].Value.Length);
        Assert.Contains("value", Refusal(Property(GraphDocument.MaxValueLength + 1)), StringComparison.Ordinal);
        Assert.Equal(GraphDocument.MaxTextLength, Parse(Note(GraphDocument.MaxTextLength)).Comments[0].Text.Length);
        Assert.Contains("text", Refusal(Note(GraphDocument.MaxTextLength + 1)), StringComparison.Ordinal);
        Assert.Equal(GraphDocument.MaxTitleLength, Parse(Title(GraphDocument.MaxTitleLength)).Groups[0].Title.Length);
        Assert.Contains("title", Refusal(Title(GraphDocument.MaxTitleLength + 1)), StringComparison.Ordinal);
    }

    [Fact]
    public void NamesLongerThanTheLimitAreRefusedAndTheLongestAreFine()
    {
        string name = new('n', GraphDocument.MaxNameLength);
        string tooLong = name + "n";

        GraphDocument graph = Parse(Doc($"<Node id=\"{name}\" type=\"{name}\"><Pin name=\"{name}\" direction=\"in\" type=\"{name}\"/><Property name=\"{name}\" value=\"\"/></Node>"));
        Assert.Equal(name, graph.Nodes.Single().Type);
        Assert.Contains("id", Refusal(Doc($"<Node id=\"{tooLong}\" type=\"t\"/>")), StringComparison.Ordinal);
        Assert.Contains("type", Refusal(Doc($"<Node id=\"a\" type=\"{tooLong}\"/>")), StringComparison.Ordinal);
        Assert.Contains("name", Refusal(Doc($"<Node id=\"a\" type=\"t\"><Pin name=\"{tooLong}\" direction=\"in\"/></Node>")), StringComparison.Ordinal);
    }

    [Fact]
    public void ADocumentThatIsNotAGraphOrIsNewerIsRefused()
    {
        Assert.Contains("its root is <Curve>", Refusal("<Curve><Key time=\"0\" value=\"0\"/></Curve>"), StringComparison.Ordinal);
        Assert.Contains("version 2", Refusal(Doc(attributes: "version=\"2\"")), StringComparison.Ordinal);
    }

    [Fact]
    public void ANotWellFormedDocumentIsAContentError() =>
        Assert.IsAssignableFrom<ContentException>(Record.Exception(() => Parse("<VisualShader></Other>")));

    // ---- The rules of validation --------------------------------------------------------------------------------------------------

    [Fact]
    public void ANodeIdIsUsedOnce()
    {
        string message = Refusal(Doc(Node("a") + "\n" + Node("b") + "\n" + Node("a")));

        Assert.Contains("the node id 'a' is used twice", message, StringComparison.Ordinal);
        Assert.Contains("(line 3)", message, StringComparison.Ordinal);
        Assert.Contains("g.vshd", message, StringComparison.Ordinal);
        Assert.Contains("used twice", Refusal(Doc("<Node id=\"7\" type=\"t\"/><Node id=\"7\" type=\"u\"/>")), StringComparison.Ordinal);
    }

    [Fact]
    public void NodeIdsAreCaseSensitive() => Assert.Equal(2, Parse(Doc(Node("a") + Node("A"))).Nodes.Count);

    [Fact]
    public void APinNameIsUsedOncePerDirection()
    {
        Assert.Contains("two input pins called 'p'", Refusal(Doc("<Node id=\"a\" type=\"t\"><Pin name=\"p\" direction=\"in\"/><Pin name=\"p\" direction=\"in\" type=\"float\"/></Node>")), StringComparison.Ordinal);
        Assert.Contains("two output pins called 'p'", Refusal(Doc("<Node id=\"a\" type=\"t\"><Pin name=\"p\" direction=\"out\"/><Pin name=\"p\" direction=\"out\"/></Node>")), StringComparison.Ordinal);

        // The same name for an input and an output is two pins; and two nodes may use the same names.
        GraphDocument graph = Parse(Doc(Node("a", "<Pin name=\"p\" direction=\"in\"/><Pin name=\"p\" direction=\"out\"/>") + Node("b", "<Pin name=\"p\" direction=\"in\"/>")));
        Assert.Equal(2, graph.Nodes[0].Pins.Count);
    }

    [Fact]
    public void APropertyNameIsUsedOncePerNodeAcrossTextsAndReferences()
    {
        Assert.Contains("the property 'p' of the node 'a' is used twice", Refusal(Doc("<Node id=\"a\" type=\"t\"><Property name=\"p\" value=\"1\"/><Property name=\"p\" value=\"2\"/></Node>")), StringComparison.Ordinal);
        Assert.Contains("used twice", Refusal(Doc("<Node id=\"a\" type=\"t\"><Property name=\"p\" value=\"1\"/><Ref name=\"p\" ref=\"res://a.png\"/></Node>")), StringComparison.Ordinal);
        Assert.Equal(2, Parse(Doc("<Node id=\"a\" type=\"t\"><Property name=\"p\" value=\"1\"/></Node><Node id=\"b\" type=\"t\"><Property name=\"p\" value=\"1\"/></Node>")).Nodes.Count);
    }

    [Theory]
    [InlineData("not|a|ref")]
    [InlineData("uid://nope")]
    public void AReferenceThatIsNotAnAssetReferenceIsRefused(string reference) =>
        Assert.Contains("not an asset reference", Refusal(Doc($"<Node id=\"a\" type=\"t\"><Ref name=\"tex\" ref=\"{reference}\"/></Node>")), StringComparison.Ordinal);

    [Fact]
    public void AReferenceMayBeAPathAUidOrBothToAnyKindOfFile()
    {
        GraphDocument graph = Parse(Doc("<Node id=\"a\" type=\"t\"><Ref name=\"p\" ref=\"res://m/a.png\"/><Ref name=\"u\" ref=\"uid://4k2m9x7q1w3ze\"/><Ref name=\"b\" ref=\"res://m/a.wcur|uid://4k2m9x7q1w3ze\"/></Node>"));

        GraphNode node = graph.Nodes[0];
        Assert.Equal("res://m/a.png", node.Properties[0].Ref.Path);
        Assert.Equal(AssetUid.Parse("uid://4k2m9x7q1w3ze"), node.Properties[1].Ref.Uid);
        Assert.Equal(("res://m/a.wcur", AssetUid.Parse("uid://4k2m9x7q1w3ze")), (node.Properties[2].Ref.Path, node.Properties[2].Ref.Uid));
        Assert.All(node.Properties, p => Assert.True(p.IsRef));
    }

    [Fact]
    public void ALinkNamesNodesAndPinsThatExist()
    {
        string nodes = Node("a") + Node("b");

        Assert.Contains("starts at the node 'x', which does not exist", Refusal(Doc(nodes + Link("x", "b"))), StringComparison.Ordinal);
        Assert.Contains("ends at the node 'x', which does not exist", Refusal(Doc(nodes + Link("a", "x"))), StringComparison.Ordinal);
        Assert.Contains("the node 'a' has no such pin", Refusal(Doc(nodes + Link("a", "b", fromPin: "nothing"))), StringComparison.Ordinal);
        Assert.Contains("the node 'b' has no such pin", Refusal(Doc(nodes + Link("a", "b", toPin: "nothing"))), StringComparison.Ordinal);
    }

    [Fact]
    public void ALinkGoesFromAnOutputPinToAnInputPin()
    {
        string nodes = Node("a") + Node("b");

        // From an input pin: it is the name of an input.
        Assert.Contains("a link starts at an output", Refusal(Doc(nodes + Link("a", "b", fromPin: "in"))), StringComparison.Ordinal);
        // To an output pin.
        Assert.Contains("a link ends at an input", Refusal(Doc(nodes + Link("a", "b", toPin: "out"))), StringComparison.Ordinal);
        // Backwards: from the input of one to the output of the other.
        Assert.Contains("a link starts at an output", Refusal(Doc(nodes + Link("a", "b", fromPin: "in", toPin: "out"))), StringComparison.Ordinal);
        GraphDocument fine = Parse(Doc(nodes + Link("a", "b")));
        Assert.Single(fine.Links);
    }

    [Fact]
    public void ALinkIsWrittenOnce()
    {
        string nodes = Node("a") + Node("b");

        string message = Refusal(Doc(nodes + Link("a", "b") + "\n" + Link("a", "b")));

        Assert.Contains("is written twice", message, StringComparison.Ordinal);
        Assert.Contains("a.out -> b.in", message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnInputPinAcceptsOneLinkUnlessTheGraphOrThePinSaysMore()
    {
        string sources = Node("a") + Node("b") + Node("c") + Node("d");
        string target = Node("t", "<Pin name=\"in\" direction=\"in\"/>");
        string Links(params string[] from) => string.Concat(from.Select(f => Link(f, "t")));

        // The default is one.
        string message = Refusal(Doc(sources + target + Links("a", "b")));
        Assert.Contains("accepts 1 link, and the link b.out -> t.in is another", message, StringComparison.Ordinal);
        Assert.Single(Parse(Doc(sources + target + Links("a"))).Links);

        // The graph says two.
        string two = "inputLinks=\"2\"";
        Assert.Equal(2, Parse(Doc(sources + target + Links("a", "b"), two)).Links.Count);
        Assert.Contains("accepts 2 links", Refusal(Doc(sources + target + Links("a", "b", "c"), two)), StringComparison.Ordinal);

        // A pin says three, over the graph's one; another pin of the graph keeps the graph's number.
        string wide = Node("t", "<Pin name=\"in\" direction=\"in\" links=\"3\"/><Pin name=\"other\" direction=\"in\"/>");
        Assert.Equal(3, Parse(Doc(sources + wide + Links("a", "b", "c"))).Links.Count);
        Assert.Contains("accepts 3 links", Refusal(Doc(sources + wide + Links("a", "b", "c", "d"))), StringComparison.Ordinal);
        Assert.Contains("accepts 1 link", Refusal(Doc(sources + wide + Link("a", "t", toPin: "other") + Link("b", "t", toPin: "other"))), StringComparison.Ordinal);

        // A pin may also say less than the graph.
        string narrow = Node("t", "<Pin name=\"in\" direction=\"in\" links=\"1\"/>");
        Assert.Contains("accepts 1 link", Refusal(Doc(sources + narrow + Links("a", "b"), two)), StringComparison.Ordinal);
    }

    [Fact]
    public void AnOutputPinAcceptsAnyNumberOfLinks()
    {
        string source = Node("s", "<Pin name=\"out\" direction=\"out\"/>");
        string targets = string.Concat(Enumerable.Range(0, 50).Select(i => Node($"t{i}")));
        string links = string.Concat(Enumerable.Range(0, 50).Select(i => Link("s", $"t{i}")));

        Assert.Equal(50, Parse(Doc(source + targets + links)).Links.Count);
    }

    [Fact]
    public void OnlyAnInputPinHasALinkLimit() =>
        Assert.Contains("only an input pin has one", Assert.Throws<ContentException>(() => new GraphDocument { Format = AssetFormats.VisualShader, Nodes = [new GraphNode("a", "t", 0, 0, [new GraphPin("o", GraphPinDirection.Out, "", 2)], [])] }.Validate()).Message, StringComparison.Ordinal);

    [Fact]
    public void ALinkFromANodeToItselfIsAllowedAndIsACycle()
    {
        GraphDocument graph = Parse(Doc(Node("a") + Link("a", "a")));

        Assert.True(graph.HasCycle());
    }

    [Fact]
    public void AGraphThatIsBuiltInMemoryIsCheckedByValidateWithTheSameRules()
    {
        GraphNode a = new("a", "t", 0, 0, [new GraphPin("o", GraphPinDirection.Out)], []);
        GraphNode b = new("b", "t", 0, 0, [new GraphPin("i", GraphPinDirection.In)], []);
        GraphDocument good = new() { Format = AssetFormats.VisualShader, Nodes = [a, b], Links = [new GraphLink("a", "o", "b", "i")] };
        good.Validate();

        string Problem(GraphDocument graph) => Assert.Throws<ContentException>(graph.Validate).Message;

        Assert.Contains("not a node graph format", Problem(new GraphDocument { Format = AssetFormats.Scene }), StringComparison.Ordinal);
        Assert.Contains("inputLinks", Problem(new GraphDocument { Format = AssetFormats.VisualShader, InputLinks = 0 }), StringComparison.Ordinal);
        Assert.Contains("used twice", Problem(new GraphDocument { Format = AssetFormats.VisualShader, Nodes = [a, a] }), StringComparison.Ordinal);
        Assert.Contains("not valid", Problem(new GraphDocument { Format = AssetFormats.VisualShader, Nodes = [new GraphNode("", "t")] }), StringComparison.Ordinal);
        Assert.Contains("not an identifier", Problem(new GraphDocument { Format = AssetFormats.VisualShader, Nodes = [new GraphNode("a", "")] }), StringComparison.Ordinal);
        Assert.Contains("not an identifier", Problem(new GraphDocument { Format = AssetFormats.VisualShader, Nodes = [new GraphNode("a", "t", 0, 0, [new GraphPin("p", GraphPinDirection.In, "bad type")], [])] }), StringComparison.Ordinal);
        Assert.Contains("identifier for a name", Problem(new GraphDocument { Format = AssetFormats.VisualShader, Nodes = [new GraphNode("a", "t", 0, 0, [new GraphPin("", GraphPinDirection.In)], [])] }), StringComparison.Ordinal);
        Assert.Contains("which is not between", Problem(new GraphDocument { Format = AssetFormats.VisualShader, Nodes = [new GraphNode("a", "t", 0, 0, [new GraphPin("p", GraphPinDirection.In, "", 0)], [])] }), StringComparison.Ordinal);
        Assert.Contains("does not exist", Problem(new GraphDocument { Format = AssetFormats.VisualShader, Nodes = [a], Links = [new GraphLink("a", "o", "b", "i")] }), StringComparison.Ordinal);
        Assert.Contains("is written twice", Problem(new GraphDocument { Format = AssetFormats.VisualShader, Nodes = [a, b], Links = [good.Links[0], good.Links[0] with { }] }), StringComparison.Ordinal);
        Assert.Contains("names no asset", Problem(new GraphDocument { Format = AssetFormats.VisualShader, Nodes = [new GraphNode("a", "t", 0, 0, [], [GraphProperty.Asset("p", default)])] }), StringComparison.Ordinal);
        Assert.Contains("used twice", Problem(new GraphDocument { Format = AssetFormats.VisualShader, Nodes = [new GraphNode("a", "t", 0, 0, [], [GraphProperty.Text("p", ""), GraphProperty.Asset("p", new AssetRef("res://x.png", AssetUid.None))])] }), StringComparison.Ordinal);
    }

    [Fact]
    public void PositionsAndSizesThatAreNotFiniteAreRefusedWhenBuiltInMemory()
    {
        string Problem(GraphDocument graph) => Assert.Throws<ContentException>(graph.Validate).Message;

        foreach (float bad in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity, 1_000_001f, -1_000_001f })
        {
            Assert.Contains("not a position", Problem(new GraphDocument { Format = AssetFormats.VisualShader, Nodes = [new GraphNode("a", "t", bad, 0)] }), StringComparison.Ordinal);
            Assert.Contains("not a position", Problem(new GraphDocument { Format = AssetFormats.VisualShader, Nodes = [new GraphNode("a", "t", 0, bad)] }), StringComparison.Ordinal);
            Assert.Contains("not a position", Problem(new GraphDocument { Format = AssetFormats.VisualShader, Comments = [new GraphComment(bad, 0, 1, 1, "")] }), StringComparison.Ordinal);
            Assert.Contains("not a position", Problem(new GraphDocument { Format = AssetFormats.VisualShader, Groups = [new GraphGroup("g", 0, bad, 1, 1)] }), StringComparison.Ordinal);
        }

        foreach (float bad in new[] { float.NaN, float.PositiveInfinity, 0f, -1f, 1_000_001f })
        {
            Assert.Contains("not a size", Problem(new GraphDocument { Format = AssetFormats.VisualShader, Comments = [new GraphComment(0, 0, bad, 1, "")] }), StringComparison.Ordinal);
            Assert.Contains("not a size", Problem(new GraphDocument { Format = AssetFormats.VisualShader, Groups = [new GraphGroup("g", 0, 0, 1, bad)] }), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void TextThatXmlCannotHoldIsRefusedWhenBuiltInMemory()
    {
        string Problem(string text) => Assert.Throws<ContentException>(new GraphDocument { Format = AssetFormats.VisualShader, Nodes = [new GraphNode("a", "t", 0, 0, [], [GraphProperty.Text("p", text)])] }.Validate).Message;

        Assert.Contains("U+0001", Problem("a\u0001b"), StringComparison.Ordinal);
        Assert.Contains("U+FFFE", Problem("\uFFFE"), StringComparison.Ordinal);
        Assert.Contains("surrogate", Problem("a\uD800b"), StringComparison.Ordinal);
        Assert.Contains("surrogate", Problem("\uDC00"), StringComparison.Ordinal);
        new GraphDocument { Format = AssetFormats.VisualShader, Nodes = [new GraphNode("a", "t", 0, 0, [], [GraphProperty.Text("p", "ok \U0001F600 \t\r\n")])] }.Validate();
    }

    [Fact]
    public void TheLimitsOfCountsAreEnforcedWhenBuiltInMemory()
    {
        string Problem(GraphDocument graph) => Assert.Throws<ContentException>(graph.Validate).Message;
        GraphNode[] nodes = [.. Enumerable.Range(0, GraphDocument.MaxNodes + 1).Select(i => new GraphNode($"n{i}", "t"))];

        Assert.Contains("more than the 4096 allowed", Problem(new GraphDocument { Format = AssetFormats.VisualShader, Nodes = nodes }), StringComparison.Ordinal);
        new GraphDocument { Format = AssetFormats.VisualShader, Nodes = nodes[..GraphDocument.MaxNodes] }.Validate();
        Assert.Contains("more than the 16384 allowed", Problem(new GraphDocument { Format = AssetFormats.VisualShader, Links = [.. Enumerable.Repeat(new GraphLink("a", "o", "b", "i"), GraphDocument.MaxLinks + 1)] }), StringComparison.Ordinal);
        Assert.Contains("comments", Problem(new GraphDocument { Format = AssetFormats.VisualShader, Comments = [.. Enumerable.Repeat(new GraphComment(0, 0, 1, 1, ""), GraphDocument.MaxComments + 1)] }), StringComparison.Ordinal);
        Assert.Contains("groups", Problem(new GraphDocument { Format = AssetFormats.VisualShader, Groups = [.. Enumerable.Repeat(new GraphGroup("g", 0, 0, 1, 1), GraphDocument.MaxGroups + 1)] }), StringComparison.Ordinal);
        GraphPin[] pins = [.. Enumerable.Range(0, GraphDocument.MaxPinsPerNode + 1).Select(i => new GraphPin($"p{i}", GraphPinDirection.In))];
        Assert.Contains("pins", Problem(new GraphDocument { Format = AssetFormats.VisualShader, Nodes = [new GraphNode("a", "t", 0, 0, pins, [])] }), StringComparison.Ordinal);
        GraphProperty[] properties = [.. Enumerable.Range(0, GraphDocument.MaxPropertiesPerNode + 1).Select(i => GraphProperty.Text($"p{i}", ""))];
        Assert.Contains("properties", Problem(new GraphDocument { Format = AssetFormats.VisualShader, Nodes = [new GraphNode("a", "t", 0, 0, [], properties)] }), StringComparison.Ordinal);
        Assert.Contains("more than the 8192 allowed", Problem(new GraphDocument { Format = AssetFormats.VisualShader, Nodes = [new GraphNode("a", "t", 0, 0, [], [GraphProperty.Text("p", new string('x', GraphDocument.MaxValueLength + 1))])] }), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("a", true)]
    [InlineData("_a", true)]
    [InlineData("a.b-c_d9", true)]
    [InlineData("", false)]
    [InlineData("9a", false)]
    [InlineData("-a", false)]
    [InlineData(".a", false)]
    [InlineData("a b", false)]
    [InlineData("a/b", false)]
    [InlineData("é", false)]
    public void IsIdentifierIsTheRuleOfTheSchema(string text, bool expected)
    {
        Assert.Equal(expected, GraphDocument.IsIdentifier(text));
        Assert.Equal(expected, Record.Exception(() => Parse(Doc($"<Node id=\"a\" type=\"{text}\"/>"))) is null);
    }

    [Theory]
    [InlineData("7", true)]
    [InlineData("9a", true)]
    [InlineData("_a", true)]
    [InlineData("-a", false)]
    [InlineData(".a", false)]
    [InlineData("", false)]
    [InlineData("a b", false)]
    public void IsNodeIdIsTheRuleOfTheSchema(string text, bool expected)
    {
        Assert.Equal(expected, GraphDocument.IsNodeId(text));
        Assert.Equal(expected, Record.Exception(() => Parse(Doc($"<Node id=\"{text}\" type=\"t\"/>"))) is null);
    }

    // ---- Cycles -------------------------------------------------------------------------------------------------------------------

    private static GraphDocument Chain(int count, params (int From, int To)[] links) => new()
    {
        Format = AssetFormats.VisualShader,
        Nodes = [.. Enumerable.Range(0, count).Select(i => new GraphNode($"n{i}", "t", 0, 0, [new GraphPin("i", GraphPinDirection.In), new GraphPin("o", GraphPinDirection.Out)], []))],
        InputLinks = 8,
        Links = [.. links.Select(l => new GraphLink($"n{l.From}", "o", $"n{l.To}", "i"))],
    };

    [Fact]
    public void AGraphWithoutALoopHasNoCycle()
    {
        Assert.False(Chain(0).HasCycle());
        Assert.False(Chain(1).HasCycle());
        Assert.False(Chain(4, (0, 1), (1, 2), (2, 3)).HasCycle());
        Assert.False(Chain(4, (0, 1), (0, 2), (1, 3), (2, 3)).HasCycle()); // a diamond: two ways to one node is not a loop
        Assert.False(Chain(5, (3, 0), (4, 1)).HasCycle());
        Chain(4, (0, 1), (0, 2), (1, 3), (2, 3)).Validate();
    }

    [Fact]
    public void ALoopIsACycleWhereverItIs()
    {
        Assert.True(Chain(1, (0, 0)).HasCycle());
        Assert.True(Chain(2, (0, 1), (1, 0)).HasCycle());
        Assert.True(Chain(3, (0, 1), (1, 2), (2, 0)).HasCycle());
        Assert.True(Chain(6, (0, 1), (1, 2), (3, 4), (4, 5), (5, 4)).HasCycle()); // a loop in a part that nothing else leads to
        Assert.True(Chain(5, (0, 1), (1, 2), (2, 3), (3, 1), (3, 4)).HasCycle()); // a loop with a tail and a head
    }

    [Fact]
    public void ACycleIsNotRefusedWhenAGraphIsRead()
    {
        GraphDocument graph = Parse(Doc(Node("a") + Node("b") + Link("a", "b") + Link("b", "a")));

        Assert.True(graph.HasCycle());
        graph.Validate();
    }

    [Fact]
    public void LinksToNodesThatDoNotExistAreLeftOutOfTheCycleCheck()
    {
        GraphDocument graph = Chain(2, (0, 1));
        GraphDocument broken = new() { Format = AssetFormats.VisualShader, Nodes = graph.Nodes, Links = [.. graph.Links, new GraphLink("n1", "o", "ghost", "i"), new GraphLink("ghost", "o", "n0", "i")] };

        Assert.False(broken.HasCycle());
    }

    [Fact]
    public void ALongChainIsCheckedWithoutRecursion()
    {
        int count = GraphDocument.MaxNodes;
        GraphDocument chain = Chain(count, [.. Enumerable.Range(0, count - 1).Select(i => (i, i + 1))]);
        GraphDocument ring = Chain(count, [.. Enumerable.Range(0, count).Select(i => (i, (i + 1) % count))]);

        Assert.False(chain.HasCycle());
        Assert.True(ring.HasCycle());
    }

    // ---- Hostile input ------------------------------------------------------------------------------------------------------------

    [Fact]
    public void ADocumentOverTheSizeLimitIsRefusedBeforeItIsParsed()
    {
        string text = Doc() + new string(' ', GraphDocument.MaxBytes);

        Assert.Contains("larger than", Refusal(text), StringComparison.Ordinal);
        Assert.Contains("larger than", Assert.Throws<ContentException>(() => GraphDocument.Parse(Encoding.UTF8.GetBytes(text).AsSpan(), "g.vshd", AssetFormats.VisualShader)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LoadNeverReadsMoreThanTheLimit()
    {
        using var project = new Project();
        project.Write("big.vshd", Doc() + new string('x', GraphDocument.MaxBytes));
        project.Write("small.vshd", Doc(Node("a")));

        Assert.Contains("larger than", Assert.Throws<ContentException>(() => GraphDocument.Load(project.Files, "res://big.vshd")).Message, StringComparison.Ordinal);
        Assert.Single(GraphDocument.Load(project.Files, "res://small.vshd").Nodes);
        Assert.Throws<FileNotFoundException>(() => GraphDocument.Load(project.Files, "res://missing.vshd"));
    }

    [Fact]
    public void TooManyOfAnythingIsRefusedWhenItIsRead()
    {
        string Nodes(int count) => string.Concat(Enumerable.Range(0, count).Select(i => $"<Node id=\"n{i}\" type=\"t\"/>"));

        Assert.Equal(GraphDocument.MaxNodes, Parse(Doc(Nodes(GraphDocument.MaxNodes))).Nodes.Count);
        Assert.IsType<ContentException>(Record.Exception(() => Parse(Doc(Nodes(GraphDocument.MaxNodes + 1)))));

        string pinsOf(int count) => Doc("<Node id=\"a\" type=\"t\">" + string.Concat(Enumerable.Range(0, count).Select(i => $"<Pin name=\"p{i}\" direction=\"out\"/>")) + "</Node>");
        Assert.Equal(GraphDocument.MaxPinsPerNode, Parse(pinsOf(GraphDocument.MaxPinsPerNode)).Nodes[0].Pins.Count);
        Assert.IsType<ContentException>(Record.Exception(() => Parse(pinsOf(GraphDocument.MaxPinsPerNode + 1))));

        string propertiesOf(int count) => Doc("<Node id=\"a\" type=\"t\">" + string.Concat(Enumerable.Range(0, count).Select(i => $"<Property name=\"p{i}\" value=\"\"/>")) + "</Node>");
        Assert.Equal(GraphDocument.MaxPropertiesPerNode, Parse(propertiesOf(GraphDocument.MaxPropertiesPerNode)).Nodes[0].Properties.Count);
        Assert.IsType<ContentException>(Record.Exception(() => Parse(propertiesOf(GraphDocument.MaxPropertiesPerNode + 1))));

        // Texts and references together are bounded by the same count.
        string mixed = Doc("<Node id=\"a\" type=\"t\">" + string.Concat(Enumerable.Range(0, 200).Select(i => $"<Property name=\"p{i}\" value=\"\"/>")) + string.Concat(Enumerable.Range(0, 100).Select(i => $"<Ref name=\"r{i}\" ref=\"res://a.png\"/>")) + "</Node>");
        Assert.Contains("properties", Refusal(mixed), StringComparison.Ordinal);

        string comments(int count) => Doc(string.Concat(Enumerable.Repeat("<Comment x=\"0\" y=\"0\" width=\"1\" height=\"1\" text=\"\"/>", count)));
        Assert.Equal(GraphDocument.MaxComments, Parse(comments(GraphDocument.MaxComments)).Comments.Count);
        Assert.IsType<ContentException>(Record.Exception(() => Parse(comments(GraphDocument.MaxComments + 1))));

        string groups(int count) => Doc(string.Concat(Enumerable.Repeat("<Group title=\"\" x=\"0\" y=\"0\" width=\"1\" height=\"1\"/>", count)));
        Assert.Equal(GraphDocument.MaxGroups, Parse(groups(GraphDocument.MaxGroups)).Groups.Count);
        Assert.IsType<ContentException>(Record.Exception(() => Parse(groups(GraphDocument.MaxGroups + 1))));
    }

    [Fact]
    public void TooManyLinksAreRefusedWhenItIsRead()
    {
        // The schema counts the elements before anything is looked up, so the links need not even be valid.
        string links(int count) => Doc(string.Concat(Enumerable.Repeat(Link("a", "b"), count)));

        Assert.Contains("Link", Refusal(links(GraphDocument.MaxLinks + 1)), StringComparison.Ordinal);
    }

    [Fact]
    public void ADocumentOfTheLargestSizesStillLoads()
    {
        // 4096 nodes in a ring, each with four input pins, an output pin and a property: as many nodes and as many links (4 each) as a graph may have.
        var nodes = new List<GraphNode>();
        for (int i = 0; i < GraphDocument.MaxNodes; i++)
        {
            nodes.Add(new GraphNode($"n{i}", "t", i, -i, [new GraphPin("a", GraphPinDirection.In), new GraphPin("b", GraphPinDirection.In), new GraphPin("c", GraphPinDirection.In), new GraphPin("d", GraphPinDirection.In), new GraphPin("o", GraphPinDirection.Out)], [GraphProperty.Text("v", "1")]));
        }

        var links = new List<GraphLink>();
        for (int i = 0; i < GraphDocument.MaxNodes; i++)
        {
            foreach (string pin in new[] { "a", "b", "c", "d" })
            {
                links.Add(new GraphLink($"n{i}", "o", $"n{(i + 1) % GraphDocument.MaxNodes}", pin));
            }
        }

        var graph = new GraphDocument { Format = AssetFormats.VisualShader, Nodes = nodes, Links = links };
        Assert.Equal(GraphDocument.MaxLinks, links.Count);
        graph.Validate();
        string xml = graph.ToXml();

        GraphDocument back = Parse(xml);
        Assert.Equal(GraphDocument.MaxNodes, back.Nodes.Count);
        Assert.Equal(GraphDocument.MaxLinks, back.Links.Count);
        Assert.True(back.HasCycle());
        Assert.Equal(xml, back.ToXml());
    }

    [Fact]
    public void DeeplyNestedAndDoctypeDocumentsAreRefused()
    {
        string deep = "<VisualShader>" + string.Concat(Enumerable.Repeat("<A>", 500)) + string.Concat(Enumerable.Repeat("</A>", 500)) + "</VisualShader>";

        Assert.IsAssignableFrom<ContentException>(Record.Exception(() => Parse(deep)));
        Assert.IsAssignableFrom<ContentException>(Record.Exception(() => Parse("<!DOCTYPE VisualShader [<!ENTITY x \"1\">]><VisualShader><Node id=\"&x;\" type=\"t\"/></VisualShader>")));
    }

    [Fact]
    public void GarbageIsAContentErrorNotACrash()
    {
        byte[] cooked = XmlBinary.Write(XmlNode.Parse(s_example));

        Assert.IsAssignableFrom<ContentException>(Record.Exception(() => GraphDocument.Parse(cooked.AsSpan(0, cooked.Length - 3), "g.vshd", AssetFormats.VisualShader)));
        Assert.IsAssignableFrom<ContentException>(Record.Exception(() => GraphDocument.Parse([0xFF, 0xFE, 0x00, 0x01], "g.vshd", AssetFormats.VisualShader)));
        Assert.IsAssignableFrom<ContentException>(Record.Exception(() => GraphDocument.Parse([], "g.vshd", AssetFormats.VisualShader)));
    }

    [Fact]
    public void ARandomlyDamagedDocumentIsNeverAnythingButAContentError()
    {
        var random = new Random(12);
        byte[] text = Encoding.UTF8.GetBytes(s_example);
        byte[] cooked = XmlBinary.Write(XmlNode.Parse(s_example));
        foreach (byte[] source in new[] { text, cooked })
        {
            for (int i = 0; i < 300; i++)
            {
                byte[] damaged = (byte[])source.Clone();
                for (int k = random.Next(1, 4); k > 0; k--)
                {
                    damaged[random.Next(damaged.Length)] = (byte)random.Next(256);
                }

                Exception? error = Record.Exception(() => GraphDocument.Parse(damaged, "g.vshd", AssetFormats.VisualShader));
                Assert.True(error is null or ContentException, error?.ToString());
            }
        }
    }

    // ---- A fuzz of valid documents ------------------------------------------------------------------------------------------------

    private static readonly string[] s_textPieces = ["", "a", " ", "x y", "<", ">", "&", "\"", "'", "\n", "\r\n", "\t", "é", "日本", "\U0001F600", "&amp;", "res://t/a.png", "1 0 0.5"];

    private static string RandomText(Random random, int maxPieces)
    {
        var text = new StringBuilder();
        for (int i = random.Next(maxPieces + 1); i > 0; i--)
        {
            text.Append(s_textPieces[random.Next(s_textPieces.Length)]);
        }

        return text.ToString();
    }

    private static float RandomCoordinate(Random random) => random.Next(5) switch
    {
        0 => 0f,
        1 => (float)Math.Round((random.NextDouble() - 0.5) * 2000, 2),
        2 => (float)((random.NextDouble() - 0.5) * 2e6),
        3 => (float)(random.NextDouble() * 1e-4),
        _ => random.Next(-5000, 5000),
    };

    private static GraphDocument RandomGraph(int seed)
    {
        var random = new Random(seed);
        int inputLinks = random.Next(1, 4);
        var nodes = new List<GraphNode>();
        for (int i = 0, count = random.Next(0, 24); i < count; i++)
        {
            string id = random.Next(3) == 0 ? $"node_{i}" : (i * 7 + 3).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var pins = new List<GraphPin>();
            for (int p = random.Next(0, 7); p > 0; p--)
            {
                var direction = random.Next(2) == 0 ? GraphPinDirection.In : GraphPinDirection.Out;
                string name = $"p{random.Next(5)}";
                if (!pins.Any(q => q.Name == name && q.Direction == direction))
                {
                    pins.Add(new GraphPin(name, direction, random.Next(3) == 0 ? "" : $"t{random.Next(3)}", direction == GraphPinDirection.In && random.Next(4) == 0 ? random.Next(1, 5) : null));
                }
            }

            var properties = new List<GraphProperty>();
            for (int p = random.Next(0, 6); p > 0; p--)
            {
                string name = $"prop{random.Next(8)}";
                if (properties.Any(q => q.Name == name))
                {
                    continue;
                }

                properties.Add(random.Next(3) == 0
                    ? GraphProperty.Asset(name, random.Next(2) == 0 ? new AssetRef($"res://assets/a{random.Next(9)}.png", AssetUid.None) : new AssetRef($"res://assets/b{random.Next(9)}.wcur", AssetUid.Parse("uid://4k2m9x7q1w3ze")))
                    : GraphProperty.Text(name, RandomText(random, 6)));
            }

            nodes.Add(new GraphNode(id, $"type.{random.Next(6)}", RandomCoordinate(random), RandomCoordinate(random), pins, properties));
        }

        // Links: random pairs of an output and an input pin, as often as the pins take them.
        var links = new List<GraphLink>();
        var counts = new Dictionary<(string, string), int>();
        for (int attempt = random.Next(0, 80); attempt > 0 && nodes.Count > 0; attempt--)
        {
            GraphNode from = nodes[random.Next(nodes.Count)];
            GraphNode to = nodes[random.Next(nodes.Count)];
            GraphPin[] outs = [.. from.Pins.Where(p => p.Direction == GraphPinDirection.Out)];
            GraphPin[] ins = [.. to.Pins.Where(p => p.Direction == GraphPinDirection.In)];
            if (outs.Length == 0 || ins.Length == 0)
            {
                continue;
            }

            var link = new GraphLink(from.Id, outs[random.Next(outs.Length)].Name, to.Id, ins[random.Next(ins.Length)].Name);
            GraphPin target = to.FindPin(link.ToPin, GraphPinDirection.In)!;
            int used = counts.GetValueOrDefault((link.ToNode, link.ToPin));
            if (links.Contains(link) || used >= (target.MaxLinks ?? inputLinks))
            {
                continue;
            }

            counts[(link.ToNode, link.ToPin)] = used + 1;
            links.Add(link);
        }

        return new GraphDocument
        {
            Uid = random.Next(2) == 0 ? AssetUid.None : AssetUid.Parse("uid://4k2m9x7q1w3ze"),
            Format = random.Next(2) == 0 ? AssetFormats.VisualShader : AssetFormats.AnimationGraph,
            InputLinks = inputLinks,
            Nodes = nodes,
            Links = links,
            Comments = [.. Enumerable.Range(0, random.Next(0, 5)).Select(_ => new GraphComment(RandomCoordinate(random), RandomCoordinate(random), random.Next(1, 900), (float)(random.NextDouble() * 500 + 0.01), RandomText(random, 10)))],
            Groups = [.. Enumerable.Range(0, random.Next(0, 4)).Select(_ => new GraphGroup(RandomText(random, 4), RandomCoordinate(random), RandomCoordinate(random), random.Next(1, 900), random.Next(1, 900)))],
        };
    }

    // Whether a node can reach itself through one or more links, found by walking every node's reachable set: slow, and so a check of HasCycle that shares none of its code.
    private static bool BruteForceHasCycle(GraphDocument graph)
    {
        ILookup<string, string> next = graph.Links.ToLookup(l => l.FromNode, l => l.ToNode);
        foreach (GraphNode start in graph.Nodes)
        {
            var seen = new HashSet<string>();
            var open = new Stack<string>(next[start.Id]);
            while (open.Count > 0)
            {
                string at = open.Pop();
                if (at == start.Id)
                {
                    return true;
                }

                if (seen.Add(at))
                {
                    foreach (string to in next[at])
                    {
                        open.Push(to);
                    }
                }
            }
        }

        return false;
    }

    [Fact]
    public void ThreeHundredRandomValidGraphsRoundTripThroughTextAndTheCookedFormAndAgreeOnCycles()
    {
        int withCycle = 0;
        int withLinks = 0;
        for (int seed = 0; seed < 300; seed++)
        {
            GraphDocument graph = RandomGraph(seed);
            graph.Validate();

            string xml = graph.ToXml();
            GraphDocument fromText = GraphDocument.Parse(xml, $"seed{seed}.vshd", graph.Format);
            Assert.True(xml == fromText.ToXml(), $"seed {seed}: the text changed when it was read and written");
            GraphDocument fromCooked = GraphDocument.Parse(XmlBinary.Write(graph.ToNode()), $"seed{seed}.vshd", graph.Format);
            Assert.True(xml == fromCooked.ToXml(), $"seed {seed}: the cooked form changed the graph");
            Assert.Equal(graph.Nodes.Select(n => n.Id), fromText.Nodes.Select(n => n.Id));
            Assert.Equal(graph.Links, fromText.Links);
            Assert.Equal(graph.Comments, fromText.Comments);
            Assert.Equal(graph.Groups, fromText.Groups);
            Assert.Equal(graph.Nodes.SelectMany(n => n.Properties).Select(p => (p.Name, p.Value, p.IsRef)), fromText.Nodes.SelectMany(n => n.Properties).Select(p => (p.Name, p.Value, p.IsRef)));
            Assert.Equal(graph.Nodes.SelectMany(n => n.Pins), fromText.Nodes.SelectMany(n => n.Pins));

            bool cycle = BruteForceHasCycle(graph);
            Assert.True(cycle == graph.HasCycle(), $"seed {seed}: HasCycle disagrees with a walk of the links");
            Assert.Equal(cycle, fromText.HasCycle());
            withCycle += cycle ? 1 : 0;
            withLinks += graph.Links.Count > 0 ? 1 : 0;
        }

        // The generator has to reach the interesting cases, or the loop proves little.
        Assert.InRange(withLinks, 100, 300);
        Assert.InRange(withCycle, 5, 250);
    }

    [Fact]
    public void ARandomlyChangedValidGraphIsAContentErrorOrAGraphThatValidates()
    {
        var random = new Random(77);
        for (int seed = 0; seed < 300; seed++)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(RandomGraph(seed).ToXml());
            if (bytes.Length == 0)
            {
                continue;
            }

            bytes[random.Next(bytes.Length)] = (byte)random.Next(32, 127);
            Exception? error = Record.Exception(() =>
            {
                GraphDocument graph = GraphDocument.Parse(bytes, "g.vshd", AssetFormats.VisualShader);
                graph.Validate();
            });
            Assert.True(error is null or ContentException, $"seed {seed}: {error}");
        }
    }

    // ---- The UID, moves, hot reload, the cooked pack ------------------------------------------------------------------------------

    private static Project WithGraphs()
    {
        var project = new Project();
        project.Write("textures/rock.png", "rock");
        project.Write("textures/moss.png", "moss");
        project.Write("graphs/lit.vshd", Doc(Node("a") + "<Node id=\"tex\" type=\"texture\"><Ref name=\"texture\" ref=\"res://textures/rock.png\"/><Property name=\"srgb\" value=\"true\"/></Node>", "version=\"1\"") + "\n");
        project.Import();
        AssetUid litUid = project.UidOf("graphs/lit.vshd");
        project.Write("graphs/scene.vshd", Doc($"<Node id=\"sub\" type=\"subgraph\"><Ref name=\"graph\" ref=\"res://graphs/lit.vshd|{litUid}\"/><Ref name=\"moss\" ref=\"res://textures/moss.png\"/></Node>", "version=\"1\"") + "\n");
        project.Import();
        return project;
    }

    [Fact]
    public void ImportGivesAGraphItsUidInTheDocumentAndKeepsWhatWasWritten()
    {
        using Project project = WithGraphs();

        AssetUid uid = project.UidOf("graphs/lit.vshd");

        Assert.False(uid.IsNone);
        Assert.Equal(uid, GraphDocument.Load(project.Files, "res://graphs/lit.vshd").Uid);
        Assert.Equal(uid, project.Assets.UidOf("res://graphs/lit.vshd"));
        Assert.StartsWith("<VisualShader version=\"1\"", project.Read("graphs/lit.vshd").ReplaceLineEndings("\n"), StringComparison.Ordinal);
        Assert.Contains($"uid=\"{uid}\"", project.Read("graphs/lit.vshd"), StringComparison.Ordinal);
        Assert.Equal("res://graphs/lit.vshd", project.Assets.Resolve(AssetRef.FromUid(uid)));
    }

    [Fact]
    public void TheUidIsKeptWhenAnExistingOneIsInTheDocument()
    {
        using var project = new Project();
        project.Write("g/a.vshd", s_example);

        project.Import();

        Assert.Equal(AssetUid.Parse("uid://4k2m9x7q1w3ze"), project.UidOf("g/a.vshd"));
        Assert.Equal(AssetUid.Parse("uid://4k2m9x7q1w3ze"), GraphDocument.Load(project.Files, "res://g/a.vshd").Uid);
    }

    [Fact]
    public void ASavedGraphKeepsItsUidAndAnEditorSavingAnUnchangedGraphChangesNothing()
    {
        using Project project = WithGraphs();
        AssetUid uid = project.UidOf("graphs/lit.vshd");
        string saved = GraphDocument.Load(project.Files, "res://graphs/lit.vshd").ToXml();

        project.Write("graphs/lit.vshd", saved);
        string again = GraphDocument.Load(project.Files, "res://graphs/lit.vshd").ToXml();

        Assert.Equal(saved, again);
        Assert.Equal(uid, project.UidOf("graphs/lit.vshd"));
    }

    [Fact]
    public void FindListsTheReferencesOfAGraphToAnAssetAndToAnotherGraph()
    {
        using Project project = WithGraphs();

        IReadOnlyList<AssetReferenceSite> textures = AssetReferences.Find(project.Assets, project.Assets.RefOf("res://textures/rock.png")).Where(s => s.Attribute != "uid").ToList();
        IReadOnlyList<AssetReferenceSite> graphs = AssetReferences.Find(project.Assets, project.Assets.RefOf("res://graphs/lit.vshd")).Where(s => s.Attribute != "uid").ToList();

        AssetReferenceSite texture = Assert.Single(textures);
        Assert.Equal(("res://graphs/lit.vshd", "Ref", "ref"), (texture.Document, texture.Element, texture.Attribute));
        AssetReferenceSite subgraph = Assert.Single(graphs);
        Assert.Equal(("res://graphs/scene.vshd", "Ref", "ref"), (subgraph.Document, subgraph.Element, subgraph.Attribute));
    }

    [Fact]
    public void MovingAnAssetARefNamesRewritesTheRefAndTheGraphStillLoads()
    {
        using Project project = WithGraphs();
        AssetUid rock = project.Assets.UidOf("res://textures/rock.png");
        string before = project.Read("graphs/lit.vshd");

        MoveReport moved = project.Assets.Move("res://textures/rock.png", "res://textures/stone/rock.png");

        Assert.True(moved.Applied);
        Assert.Equal(["res://graphs/lit.vshd"], moved.References.Documents);
        Assert.Equal(before.Replace("res://textures/rock.png", "res://textures/stone/rock.png", StringComparison.Ordinal), project.Read("graphs/lit.vshd"));
        GraphProperty texture = GraphDocument.Load(project.Files, "res://graphs/lit.vshd").FindNode("tex")!.FindProperty("texture")!;
        Assert.True(texture.IsRef);
        Assert.Equal("res://textures/stone/rock.png", texture.Ref.Path);
        Assert.Equal("res://textures/stone/rock.png", project.Assets.Resolve(AssetRef.FromUid(rock)));
    }

    [Fact]
    public void MovingAGraphRewritesTheGraphsThatNameItAndKeepsItsUid()
    {
        using Project project = WithGraphs();
        AssetUid uid = project.UidOf("graphs/lit.vshd");

        MoveReport moved = project.Assets.Move("res://graphs/lit.vshd", "res://graphs/shared/lit.vshd");

        Assert.True(moved.Applied);
        Assert.Equal(uid, project.UidOf("graphs/shared/lit.vshd"));
        Assert.Equal(["res://graphs/scene.vshd"], moved.References.Documents);
        GraphProperty sub = GraphDocument.Load(project.Files, "res://graphs/scene.vshd").FindNode("sub")!.FindProperty("graph")!;
        Assert.Equal(new AssetRef("res://graphs/shared/lit.vshd", uid), sub.Ref);
        // The text of the rest of the document is left as it was.
        Assert.Contains("<Ref name=\"moss\" ref=\"res://textures/moss.png\"/>", project.Read("graphs/scene.vshd"), StringComparison.Ordinal);
    }

    [Fact]
    public void ARefMovedByHandIsFoundByItsUid()
    {
        using Project project = WithGraphs();
        AssetUid uid = project.UidOf("graphs/lit.vshd");
        Directory.CreateDirectory(Path.Combine(project.Root, "elsewhere"));
        File.Move(Path.Combine(project.Root, "graphs", "lit.vshd"), Path.Combine(project.Root, "elsewhere", "other.vshd"));
        project.Assets.Refresh();

        AssetRef reference = GraphDocument.Load(project.Files, "res://graphs/scene.vshd").FindNode("sub")!.FindProperty("graph")!.Ref;

        Assert.Equal("res://elsewhere/other.vshd", project.Assets.Resolve(reference));
        Assert.Equal(uid, reference.Uid);
    }

    [Fact]
    public void ACookedPackHoldsAGraphAsBinaryXmlThatReadsBackTheSame()
    {
        using Project project = WithGraphs();
        using var outFolder = new TempFolder();
        string output = Path.Combine(outFolder.Root, "game.wpak");

        PackReport report = GamePacker.Pack(new PackRequest { Folder = project.Root, Output = output, Cooked = true });

        using var pack = PackSource.Open(report.Parts[0]);
        var files = new VirtualFileSystem();
        files.Mount("res://", pack);
        byte[] cooked = files.ReadAllBytes("res://graphs/scene.vshd");
        Assert.True(XmlBinary.IsBinary(cooked));
        Assert.Equal(3, report.CookedDocuments); // the two graphs and the UID list

        GraphDocument fromPack = GraphDocument.Load(files, "res://graphs/scene.vshd");
        GraphDocument fromFolder = GraphDocument.Load(project.Files, "res://graphs/scene.vshd");
        Assert.Equal(fromFolder.ToXml(), fromPack.ToXml());
        Assert.Equal(project.UidOf("graphs/scene.vshd"), fromPack.Uid);
        Assert.Equal(fromPack.Uid, AuthoredAssets.ReadUid(cooked));
        Assert.True(GraphDocument.Load(files, "res://graphs/lit.vshd").FindNode("tex")!.FindProperty("texture")!.IsRef);
    }

    [Fact]
    public void AGraphParsedFromCookedBytesIsTheOneParsedFromText()
    {
        byte[] cooked = XmlBinary.Write(XmlNode.Parse(s_example));

        GraphDocument fromCooked = GraphDocument.Parse(cooked, "g.vshd", AssetFormats.VisualShader);

        Assert.True(XmlBinary.IsBinary(cooked));
        Assert.Equal(s_example, fromCooked.ToXml());
        Assert.Equal(AssetUid.Parse("uid://4k2m9x7q1w3ze"), AuthoredAssets.ReadUid(cooked));
    }
}
