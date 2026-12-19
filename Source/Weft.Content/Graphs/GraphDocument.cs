using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Xml;
using Weft.Core.Assets;

namespace Weft.Content.Graphs;

/// <summary>
/// A node graph document as it is written: the <see cref="Format"/> it is in (a visual shader, <c>.vshd</c>, or an animation graph, <c>.wagh</c>: the extension says what the graph is for), its <see cref="Nodes"/> with
/// their pins and properties, the <see cref="Links"/> from output pins to input pins, and the notes (<see cref="Comments"/>) and frames (<see cref="Groups"/>) of the editor. It is the generic layer that graph editors
/// build on: it says which nodes are linked and where they are drawn, and nothing about what a node type does or whether two pin types fit. A consumer reads the nodes of its own format and checks the rest.
/// <para>
/// Read with <see cref="Parse(ReadOnlySpan{byte}, string, AssetFormat)"/> or <see cref="Load"/>, which check the document against the embedded <c>Graphs/graph.xsd</c> and then <see cref="Validate"/>: node ids are unique, the pins of a
/// node are unique by name and direction, every link goes from an existing output pin to an existing input pin, no link is written twice, and an input pin has no more links than it accepts (one unless the graph or the pin
/// says more; an output pin accepts any number). A loop is <em>not</em> refused, since a state machine may loop: <see cref="HasCycle"/> tells a consumer that wants none. Hostile input is refused: more than
/// <see cref="MaxBytes"/>, more nodes, links, pins, properties, notes or frames than the limits, names that are not identifiers, positions that are not finite.
/// </para>
/// <para>
/// <see cref="ToXml"/> writes the document the same way every time (the nodes, links, notes and frames in the order of the lists, a node's pins before its properties), so a document that is read and written back
/// gives the same text and an editor that saves does not churn the file.
/// </para>
/// </summary>
public sealed class GraphDocument
{
    /// <summary>The largest document read, in bytes. A big graph of a thousand nodes is a few hundred KB; a bigger file is refused rather than parsed.</summary>
    public const int MaxBytes = 8 * 1024 * 1024;

    /// <summary>The most nodes a graph may hold.</summary>
    public const int MaxNodes = 4096;

    /// <summary>The most links a graph may hold.</summary>
    public const int MaxLinks = 16384;

    /// <summary>The most pins one node may have.</summary>
    public const int MaxPinsPerNode = 64;

    /// <summary>The most properties (texts and assets together) one node may have.</summary>
    public const int MaxPropertiesPerNode = 256;

    /// <summary>The most notes a graph may hold.</summary>
    public const int MaxComments = 1024;

    /// <summary>The most frames a graph may hold.</summary>
    public const int MaxGroups = 256;

    /// <summary>The most characters of a name (an identifier or a node id).</summary>
    public const int MaxNameLength = 64;

    /// <summary>The most characters of the text of a property.</summary>
    public const int MaxValueLength = 8192;

    /// <summary>The most characters of a note.</summary>
    public const int MaxTextLength = 4096;

    /// <summary>The most characters of the title of a frame.</summary>
    public const int MaxTitleLength = 256;

    /// <summary>The largest distance of a position from the origin, in graph units, in either direction; also the largest width or height.</summary>
    public const float MaxCoordinate = 1_000_000f;

    /// <summary>The most links an input pin may be allowed to have.</summary>
    public const int MaxInputLinks = 1024;

    /// <summary>The number of links an input pin accepts when neither the graph nor the pin says.</summary>
    public const int DefaultInputLinks = 1;

    // Every graph format has the same schema resource: one layout, one root element for each format.
    private static readonly Lazy<SchemaSet> s_schema = new(() =>
    {
        using Stream stream = typeof(GraphDocument).Assembly.GetManifestResourceStream(AssetFormats.VisualShader.SchemaResource!) ?? throw new InvalidOperationException("The embedded schema of node graphs is missing.");
        using var reader = new StreamReader(stream);
        var set = new SchemaSet();
        set.LoadText(reader.ReadToEnd(), "graph.xsd");
        return set;
    });

    /// <summary>The <c>uid</c> of the document, or <see cref="AssetUid.None"/> when it has none yet (the importer gives it one).</summary>
    public AssetUid Uid { get; init; }

    /// <summary>
    /// The format the document is in: <see cref="AssetFormats.VisualShader"/> or <see cref="AssetFormats.AnimationGraph"/>. It decides the root element and what the graph is for; the file's extension says it, and
    /// reading takes it from the caller (<see cref="Parse(ReadOnlySpan{byte}, string, AssetFormat)"/>) or from the path (<see cref="Load"/>).
    /// </summary>
    public required AssetFormat Format { get; init; }

    /// <summary>The version of the format the document is written in, 1 when it does not say. This engine reads 1.</summary>
    public int Version { get; init; } = 1;

    /// <summary>How many links an input pin accepts when the pin does not say, 1 to <see cref="MaxInputLinks"/>; <see cref="DefaultInputLinks"/> (one) by default. An output pin accepts any number.</summary>
    public int InputLinks { get; init; } = DefaultInputLinks;

    /// <summary>The nodes, in file order. An id is used once.</summary>
    public IReadOnlyList<GraphNode> Nodes { get; init; } = [];

    /// <summary>The links, in file order.</summary>
    public IReadOnlyList<GraphLink> Links { get; init; } = [];

    /// <summary>The notes, in file order.</summary>
    public IReadOnlyList<GraphComment> Comments { get; init; } = [];

    /// <summary>The frames, in file order.</summary>
    public IReadOnlyList<GraphGroup> Groups { get; init; } = [];

    /// <summary>The node with the id <paramref name="id"/>, or null.</summary>
    public GraphNode? FindNode(string id)
    {
        foreach (GraphNode node in Nodes)
        {
            if (node.Id == id)
            {
                return node;
            }
        }

        return null;
    }

    private static readonly System.Buffers.SearchValues<char> s_identifierCharacters = System.Buffers.SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_.-");

    /// <summary>
    /// Whether <paramref name="name"/> is an identifier as the format means it (a node type, a pin name or type, a property name): a letter or underscore, then letters, digits, underscores, dots and hyphens, up to
    /// <see cref="MaxNameLength"/> characters. Letters are those of ASCII.
    /// </summary>
    public static bool IsIdentifier(string name) =>
        name.Length is > 0 and <= MaxNameLength && (IsLetter(name[0]) || name[0] == '_') && name.AsSpan(1).IndexOfAnyExcept(s_identifierCharacters) < 0;

    /// <summary>Whether <paramref name="format"/> is one of the node graph formats (<see cref="AssetFormats.VisualShader"/>, <see cref="AssetFormats.AnimationGraph"/>).</summary>
    public static bool IsGraphFormat(AssetFormat format)
    {
        ArgumentNullException.ThrowIfNull(format);
        return format == AssetFormats.VisualShader || format == AssetFormats.AnimationGraph;
    }

    /// <summary>Whether <paramref name="id"/> is a node id: like an identifier, but it may also start with a digit, so that an integer is one (<c>"7"</c>, <c>"n3"</c>, <c>"base_color"</c>).</summary>
    public static bool IsNodeId(string id) =>
        id.Length is > 0 and <= MaxNameLength && (IsLetter(id[0]) || IsDigit(id[0]) || id[0] == '_') && id.AsSpan(1).IndexOfAnyExcept(s_identifierCharacters) < 0;

    private static bool IsLetter(char c) => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z');

    private static bool IsDigit(char c) => c is >= '0' and <= '9';

    // ---- Reading ------------------------------------------------------------------------------------------------------------------

    /// <summary>Reads the graph at <paramref name="path"/>, text or cooked, never reading more than <see cref="MaxBytes"/> of it. The format is the one of the path's extension.</summary>
    /// <exception cref="ContentException">The path is not that of a node graph, the file is too big or not a node graph, or breaks a rule of the format.</exception>
    /// <exception cref="FileNotFoundException">No source has the file.</exception>
    public static GraphDocument Load(VirtualFileSystem files, string path)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(path);
        AssetFormat format = FormatOf(path);
        using Stream stream = files.OpenRead(path);
        if (stream.CanSeek && stream.Length > MaxBytes)
        {
            throw TooBig(path);
        }

        using var copy = new MemoryStream();
        byte[] chunk = new byte[64 * 1024];
        int read;
        while ((read = stream.Read(chunk)) > 0)
        {
            if (copy.Length + read > MaxBytes)
            {
                throw TooBig(path);
            }

            copy.Write(chunk, 0, read);
        }

        return Parse(copy.GetBuffer().AsSpan(0, (int)copy.Length), path, format);
    }

    /// <summary>The node graph format of the file at <paramref name="path"/> by its extension.</summary>
    /// <exception cref="ContentException">The extension is not that of a node graph.</exception>
    public static AssetFormat FormatOf(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return AssetFormats.Find(path) is { } format && IsGraphFormat(format) ? format : throw new ContentException($"{path} is not a node graph: its extension is not {AssetFormats.VisualShader.Extension} or {AssetFormats.AnimationGraph.Extension}.");
    }

    /// <summary>Reads the graph in <paramref name="text"/>; <paramref name="origin"/> names it in errors.</summary>
    /// <param name="text">The document.</param>
    /// <param name="origin">The path to name in errors.</param>
    /// <param name="format">The format the document must be in: its root element is the one the format names.</param>
    /// <exception cref="ContentException">The text is too long, not a node graph of <paramref name="format"/>, or breaks a rule of the format.</exception>
    public static GraphDocument Parse(string text, string origin, AssetFormat format)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > MaxBytes)
        {
            throw TooBig(origin);
        }

        return Parse(Encoding.UTF8.GetBytes(text), origin, format);
    }

    /// <summary>Reads the graph in <paramref name="bytes"/>: UTF-8 text (with or without a byte order mark), or cooked XML as a shipped pack holds it.</summary>
    /// <param name="bytes">The file's bytes.</param>
    /// <param name="origin">The path to name in errors.</param>
    /// <param name="format">The format the document must be in: <see cref="AssetFormats.VisualShader"/> or <see cref="AssetFormats.AnimationGraph"/>. Its root element is the one the document must have.</param>
    /// <exception cref="ContentException">The bytes are too many, not well-formed or damaged, not a node graph of <paramref name="format"/>, or break a rule of the format (the message says which and where).</exception>
    /// <exception cref="ArgumentException"><paramref name="format"/> is not a node graph format.</exception>
    public static GraphDocument Parse(ReadOnlySpan<byte> bytes, string origin, AssetFormat format)
    {
        ArgumentNullException.ThrowIfNull(origin);
        ArgumentNullException.ThrowIfNull(format);
        if (!IsGraphFormat(format))
        {
            throw new ArgumentException($"{format.Label} is not a node graph format.", nameof(format));
        }

        if (bytes.Length > MaxBytes)
        {
            throw TooBig(origin);
        }

        AuthoredDocument document;
        try
        {
            document = AuthoredDocument.Read(bytes, format, origin, s_schema.Value);
        }
        catch (FormatException e)
        {
            throw new ContentException(e.Message, e);
        }

        XmlNode root = document.Root;
        var nodes = new List<GraphNode>(root.Children.Count);
        var nodeLines = new List<int>();
        var links = new List<GraphLink>();
        var linkLines = new List<int>();
        var comments = new List<GraphComment>();
        var groups = new List<GraphGroup>();
        foreach (XmlNode child in root.Children)
        {
            switch (child.Name)
            {
                case "Node":
                    nodes.Add(ReadNode(child, origin));
                    nodeLines.Add(child.Line);
                    break;
                case "Link":
                    links.Add(new GraphLink(child.Attribute("from")!, child.Attribute("fromPin")!, child.Attribute("to")!, child.Attribute("toPin")!));
                    linkLines.Add(child.Line);
                    break;
                case "Comment":
                    comments.Add(new GraphComment(Number(child, "x", origin), Number(child, "y", origin), Number(child, "width", origin), Number(child, "height", origin), child.Attribute("text")!));
                    break;
                default:
                    groups.Add(new GraphGroup(child.Attribute("title")!, Number(child, "x", origin), Number(child, "y", origin), Number(child, "width", origin), Number(child, "height", origin)));
                    break;
            }
        }

        var graph = new GraphDocument
        {
            Uid = document.Uid,
            Format = format,
            Version = document.Version == 0 ? format.Version : document.Version,
            InputLinks = root.HasAttribute("inputLinks") ? int.Parse(root.Attribute("inputLinks")!.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture) : DefaultInputLinks,
            Nodes = nodes,
            Links = links,
            Comments = comments,
            Groups = groups,
        };
        graph.Check(origin, nodeLines, linkLines);
        return graph;
    }

    private static ContentException TooBig(string origin) => new($"{origin}: the node graph is larger than the {MaxBytes / (1024 * 1024)} MB allowed.");

    private static GraphNode ReadNode(XmlNode node, string origin)
    {
        var pins = new List<GraphPin>();
        var properties = new List<GraphProperty>();
        foreach (XmlNode child in node.Children)
        {
            switch (child.Name)
            {
                case "Pin":
                    pins.Add(new GraphPin(
                        child.Attribute("name")!,
                        child.Attribute("direction") == "in" ? GraphPinDirection.In : GraphPinDirection.Out,
                        child.Attribute("type") ?? "",
                        child.HasAttribute("links") ? int.Parse(child.Attribute("links")!.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture) : null));
                    break;
                case "Property":
                    properties.Add(GraphProperty.Text(child.Attribute("name")!, child.Attribute("value")!));
                    break;
                default:
                    string text = child.Attribute("ref")!;
                    if (!AssetRef.TryParse(text, out AssetRef reference) || reference.IsEmpty)
                    {
                        throw new ContentException($"{origin} (line {child.Line}): the property '{child.Attribute("name")}' of the node '{node.Attribute("id")}' is '{text}', which is not an asset reference (a path, a uid://, or path|uid://).");
                    }

                    properties.Add(GraphProperty.Asset(child.Attribute("name")!, reference));
                    break;
            }
        }

        return new GraphNode(node.Attribute("id")!, node.Attribute("type")!, node.HasAttribute("x") ? Number(node, "x", origin) : 0f, node.HasAttribute("y") ? Number(node, "y", origin) : 0f, pins, properties);
    }

    // The schema checked the text is a number in range; this only makes the value a float.
    private static float Number(XmlNode node, string name, string origin)
    {
        string text = node.Attribute(name)!;
        float number = (float)double.Parse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture);
        return float.IsFinite(number) ? number : throw new ContentException($"{origin} (line {node.Line}): '{text.Trim()}' in {name} is too large for a number.");
    }

    // ---- Validating ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Checks the rules that a document that was read already meets, for one that was built or changed in memory: names are identifiers, positions are finite, the counts are within the limits, node ids are unique, the pins of a node
    /// are unique by name and direction, every link goes from an existing output pin to an existing input pin, no link is repeated, and an input pin has no more links than it accepts. A loop is not a fault: see <see cref="HasCycle"/>.
    /// Writing (<see cref="ToXml"/>) checks nothing, so that an editor can save a graph that is not finished; a graph that fails here does not load again.
    /// </summary>
    /// <exception cref="ContentException">The graph breaks a rule; the message says which node, pin or link.</exception>
    public void Validate() => Check("the graph", null, null);

    private void Check(string origin, List<int>? nodeLines, List<int>? linkLines)
    {
        string At(int line) => line > 0 ? $"{origin} (line {line}): " : $"{origin}: ";
        int NodeLine(int index) => nodeLines is not null && index < nodeLines.Count ? nodeLines[index] : 0;
        int LinkLine(int index) => linkLines is not null && index < linkLines.Count ? linkLines[index] : 0;

        if (!IsGraphFormat(Format))
        {
            throw new ContentException($"{origin}: {Format.Label} is not a node graph format.");
        }

        if (InputLinks is < 1 or > MaxInputLinks)
        {
            throw new ContentException($"{origin}: inputLinks is {InputLinks}, which is not between 1 and {MaxInputLinks}.");
        }

        Limit(origin, Nodes.Count, MaxNodes, "nodes");
        Limit(origin, Links.Count, MaxLinks, "links");
        Limit(origin, Comments.Count, MaxComments, "comments");
        Limit(origin, Groups.Count, MaxGroups, "groups");

        var byId = new Dictionary<string, GraphNode>(Nodes.Count, StringComparer.Ordinal);
        for (int i = 0; i < Nodes.Count; i++)
        {
            GraphNode node = Nodes[i];
            string where = At(NodeLine(i));
            if (!IsNodeId(node.Id))
            {
                throw new ContentException($"{where}the node id '{node.Id}' is not valid (letters, digits, _ . and -, at most {MaxNameLength} characters).");
            }

            if (!byId.TryAdd(node.Id, node))
            {
                throw new ContentException($"{where}the node id '{node.Id}' is used twice.");
            }

            if (!IsIdentifier(node.Type))
            {
                throw new ContentException($"{where}the type '{node.Type}' of the node '{node.Id}' is not an identifier.");
            }

            CheckPosition(node.X, node.Y, $"{where}the node '{node.Id}'");
            if (node.Pins.Count > MaxPinsPerNode)
            {
                throw new ContentException($"{where}the node '{node.Id}' has {node.Pins.Count} pins, more than the {MaxPinsPerNode} allowed.");
            }

            var pinNames = new HashSet<(string, GraphPinDirection)>();
            foreach (GraphPin pin in node.Pins)
            {
                string direction = pin.Direction == GraphPinDirection.In ? "input" : "output";
                if (!IsIdentifier(pin.Name))
                {
                    throw new ContentException($"{where}the pin '{pin.Name}' of the node '{node.Id}' does not have an identifier for a name.");
                }

                if (pin.Type.Length > 0 && !IsIdentifier(pin.Type))
                {
                    throw new ContentException($"{where}the type '{pin.Type}' of the pin '{pin.Name}' of the node '{node.Id}' is not an identifier.");
                }

                if (!pinNames.Add((pin.Name, pin.Direction)))
                {
                    throw new ContentException($"{where}the node '{node.Id}' has two {direction} pins called '{pin.Name}'.");
                }

                if (pin.MaxLinks is { } limit)
                {
                    if (pin.Direction == GraphPinDirection.Out)
                    {
                        throw new ContentException($"{where}the output pin '{pin.Name}' of the node '{node.Id}' has a link limit; only an input pin has one.");
                    }

                    if (limit is < 1 or > MaxInputLinks)
                    {
                        throw new ContentException($"{where}the input pin '{pin.Name}' of the node '{node.Id}' accepts {limit} links, which is not between 1 and {MaxInputLinks}.");
                    }
                }
            }

            if (node.Properties.Count > MaxPropertiesPerNode)
            {
                throw new ContentException($"{where}the node '{node.Id}' has {node.Properties.Count} properties, more than the {MaxPropertiesPerNode} allowed.");
            }

            var propertyNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (GraphProperty property in node.Properties)
            {
                if (!IsIdentifier(property.Name))
                {
                    throw new ContentException($"{where}the property '{property.Name}' of the node '{node.Id}' does not have an identifier for a name.");
                }

                if (!propertyNames.Add(property.Name))
                {
                    throw new ContentException($"{where}the property '{property.Name}' of the node '{node.Id}' is used twice.");
                }

                if (property.Value.Length > MaxValueLength)
                {
                    throw new ContentException($"{where}the property '{property.Name}' of the node '{node.Id}' is {property.Value.Length} characters long, more than the {MaxValueLength} allowed.");
                }

                if (property.IsRef && property.Ref.IsEmpty)
                {
                    throw new ContentException($"{where}the property '{property.Name}' of the node '{node.Id}' names no asset.");
                }

                CheckText(property.Value, $"{where}the property '{property.Name}' of the node '{node.Id}'");
            }
        }

        var seen = new HashSet<GraphLink>();
        var counts = new Dictionary<(string Node, string Pin), int>();
        for (int i = 0; i < Links.Count; i++)
        {
            GraphLink link = Links[i];
            string where = At(LinkLine(i));
            string name = $"{link.FromNode}.{link.FromPin} -> {link.ToNode}.{link.ToPin}";
            if (!byId.TryGetValue(link.FromNode, out GraphNode? from))
            {
                throw new ContentException($"{where}the link {name} starts at the node '{link.FromNode}', which does not exist.");
            }

            if (!byId.TryGetValue(link.ToNode, out GraphNode? to))
            {
                throw new ContentException($"{where}the link {name} ends at the node '{link.ToNode}', which does not exist.");
            }

            if (from.FindPin(link.FromPin, GraphPinDirection.Out) is null)
            {
                string reason = from.FindPin(link.FromPin, GraphPinDirection.In) is null ? "has no such pin" : "has an input pin of that name, and a link starts at an output";
                throw new ContentException($"{where}the link {name} starts at '{link.FromPin}', but the node '{link.FromNode}' {reason}.");
            }

            GraphPin? target = to.FindPin(link.ToPin, GraphPinDirection.In);
            if (target is null)
            {
                string reason = to.FindPin(link.ToPin, GraphPinDirection.Out) is null ? "has no such pin" : "has an output pin of that name, and a link ends at an input";
                throw new ContentException($"{where}the link {name} ends at '{link.ToPin}', but the node '{link.ToNode}' {reason}.");
            }

            if (!seen.Add(link))
            {
                throw new ContentException($"{where}the link {name} is written twice.");
            }

            int count = counts.GetValueOrDefault((link.ToNode, link.ToPin)) + 1;
            counts[(link.ToNode, link.ToPin)] = count;
            int accepted = target.MaxLinks ?? InputLinks;
            if (count > accepted)
            {
                throw new ContentException($"{where}the input pin '{link.ToPin}' of the node '{link.ToNode}' accepts {accepted} link{(accepted == 1 ? "" : "s")}, and the link {name} is another.");
            }
        }

        foreach (GraphComment comment in Comments)
        {
            CheckPosition(comment.X, comment.Y, $"{origin}: a comment");
            CheckExtent(comment.Width, comment.Height, "a comment");
            if (comment.Text.Length > MaxTextLength)
            {
                throw new ContentException($"{origin}: a comment is {comment.Text.Length} characters long, more than the {MaxTextLength} allowed.");
            }

            CheckText(comment.Text, "a comment");
        }

        foreach (GraphGroup group in Groups)
        {
            CheckPosition(group.X, group.Y, $"{origin}: the group '{group.Title}'");
            CheckExtent(group.Width, group.Height, $"the group '{group.Title}'");
            if (group.Title.Length > MaxTitleLength)
            {
                throw new ContentException($"{origin}: a group title is {group.Title.Length} characters long, more than the {MaxTitleLength} allowed.");
            }

            CheckText(group.Title, "a group title");
        }

        void CheckPosition(float x, float y, string what)
        {
            if (!float.IsFinite(x) || !float.IsFinite(y) || Math.Abs(x) > MaxCoordinate || Math.Abs(y) > MaxCoordinate)
            {
                throw new ContentException($"{what} is at ({x}, {y}), which is not a position within {MaxCoordinate:0} units of the origin.");
            }
        }

        void CheckExtent(float width, float height, string what)
        {
            if (!float.IsFinite(width) || !float.IsFinite(height) || width <= 0 || height <= 0 || width > MaxCoordinate || height > MaxCoordinate)
            {
                throw new ContentException($"{origin}: {what} is {width} by {height}, which is not a size above 0 and at most {MaxCoordinate:0}.");
            }
        }

        void CheckText(string text, string what)
        {
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                {
                    i++;
                }
                else if (char.IsSurrogate(c))
                {
                    throw new ContentException($"{origin}: {what} has half of a surrogate pair, which is not text.");
                }
                else if (!System.Xml.XmlConvert.IsXmlChar(c))
                {
                    throw new ContentException($"{origin}: {what} has the character U+{(int)c:X4}, which XML cannot hold.");
                }
            }
        }
    }

    private static void Limit(string origin, int count, int limit, string what)
    {
        if (count > limit)
        {
            throw new ContentException($"{origin}: {count} {what}, more than the {limit} allowed.");
        }
    }

    // ---- Cycles -------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Whether following the links from node to node can come back to a node it left, including a link from a node to itself. A visual shader that must be evaluated in order has none; a state machine may
    /// have them, which is why reading a graph does not refuse one. Links that name a node that does not exist are ignored.
    /// </summary>
    public bool HasCycle()
    {
        var index = new Dictionary<string, int>(Nodes.Count, StringComparer.Ordinal);
        foreach (GraphNode node in Nodes)
        {
            index.TryAdd(node.Id, index.Count);
        }

        int[] incoming = new int[index.Count];
        var outgoing = new List<int>?[index.Count];
        foreach (GraphLink link in Links)
        {
            if (!index.TryGetValue(link.FromNode, out int from) || !index.TryGetValue(link.ToNode, out int to))
            {
                continue;
            }

            (outgoing[from] ??= []).Add(to);
            incoming[to]++;
        }

        // Kahn's algorithm: take away the nodes nothing links to, again and again; what remains is on a cycle or after one.
        var ready = new Stack<int>();
        for (int i = 0; i < incoming.Length; i++)
        {
            if (incoming[i] == 0)
            {
                ready.Push(i);
            }
        }

        int removed = 0;
        while (ready.Count > 0)
        {
            int node = ready.Pop();
            removed++;
            if (outgoing[node] is not { } targets)
            {
                continue;
            }

            foreach (int target in targets)
            {
                if (--incoming[target] == 0)
                {
                    ready.Push(target);
                }
            }
        }

        return removed < incoming.Length;
    }

    // ---- Writing ------------------------------------------------------------------------------------------------------------------

    /// <summary>The document as XML elements, the form <see cref="ToXml"/> writes and <see cref="Parse(string, string)"/> reads back. Nothing is checked (see <see cref="Validate"/>).</summary>
    public XmlNode ToNode()
    {
        var root = new XmlNode(Format.RootElement!);
        root.SetAttribute("version", Version.ToString(CultureInfo.InvariantCulture));
        if (!Uid.IsNone)
        {
            root.SetAttribute("uid", Uid.ToString());
        }

        if (InputLinks != DefaultInputLinks)
        {
            root.SetAttribute("inputLinks", InputLinks.ToString(CultureInfo.InvariantCulture));
        }

        foreach (GraphNode node in Nodes)
        {
            var element = new XmlNode("Node");
            element.SetAttribute("id", node.Id);
            element.SetAttribute("type", node.Type);
            element.SetAttribute("x", Text(node.X));
            element.SetAttribute("y", Text(node.Y));
            foreach (GraphPin pin in node.Pins)
            {
                var pinElement = new XmlNode("Pin");
                pinElement.SetAttribute("name", pin.Name);
                pinElement.SetAttribute("direction", pin.Direction == GraphPinDirection.In ? "in" : "out");
                if (pin.Type.Length > 0)
                {
                    pinElement.SetAttribute("type", pin.Type);
                }

                if (pin.MaxLinks is { } limit)
                {
                    pinElement.SetAttribute("links", limit.ToString(CultureInfo.InvariantCulture));
                }

                element.Children.Add(pinElement);
            }

            foreach (GraphProperty property in node.Properties)
            {
                var propertyElement = new XmlNode(property.IsRef ? "Ref" : "Property");
                propertyElement.SetAttribute("name", property.Name);
                propertyElement.SetAttribute(property.IsRef ? "ref" : "value", property.IsRef ? property.Ref.ToString() : property.Value);
                element.Children.Add(propertyElement);
            }

            root.Children.Add(element);
        }

        foreach (GraphLink link in Links)
        {
            var element = new XmlNode("Link");
            element.SetAttribute("from", link.FromNode);
            element.SetAttribute("fromPin", link.FromPin);
            element.SetAttribute("to", link.ToNode);
            element.SetAttribute("toPin", link.ToPin);
            root.Children.Add(element);
        }

        foreach (GraphComment comment in Comments)
        {
            var element = new XmlNode("Comment");
            element.SetAttribute("x", Text(comment.X));
            element.SetAttribute("y", Text(comment.Y));
            element.SetAttribute("width", Text(comment.Width));
            element.SetAttribute("height", Text(comment.Height));
            element.SetAttribute("text", comment.Text);
            root.Children.Add(element);
        }

        foreach (GraphGroup group in Groups)
        {
            var element = new XmlNode("Group");
            element.SetAttribute("title", group.Title);
            element.SetAttribute("x", Text(group.X));
            element.SetAttribute("y", Text(group.Y));
            element.SetAttribute("width", Text(group.Width));
            element.SetAttribute("height", Text(group.Height));
            root.Children.Add(element);
        }

        return root;
    }

    /// <summary>
    /// The document as text, ready to be saved as a file of its <see cref="Format"/>. The same graph always gives the same text, and a graph that is read and written gives back the text it was written as, so saving does not
    /// change a file that did not change.
    /// </summary>
    public string ToXml() => ToNode().ToXml();

    private static string Text(float value) => value.ToString("R", CultureInfo.InvariantCulture);
}
