using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Xml;
using Weft.Core.Assets;

namespace Weft.Content.Terrain;

/// <summary>One painted layer of a terrain: the material whose textures cover the ground where the layer's weight is, and how big those textures are on the ground.</summary>
/// <param name="Material">The <c>.wmat</c> material, as an asset reference.</param>
/// <param name="Tiling">Metres of ground that one repeat of the material's textures covers, above 0.</param>
public readonly record struct TerrainLayer(AssetRef Material, float Tiling)
{
    /// <summary>The tiling of a layer that does not say: 4 metres.</summary>
    public const float DefaultTiling = 4f;
}

/// <summary>
/// A terrain document (<c>.wter</c>): the size of the square of ground, how many heights it has and the range of heights they span, the names of its map files (the heightmap, up to two splat maps, a map of holes) and its
/// layers (<see cref="TerrainLayer"/>: a material and a tiling each, up to <see cref="MaxLayers"/>). Its format is the row <see cref="AssetFormats.Terrain"/>; the <c>uid</c> in its root is its identity, and a cooked pack
/// holds it as cooked XML, which <see cref="Load"/> and <see cref="Parse(ReadOnlySpan{byte}, string)"/> read as they read text. The maps themselves are PNG files named relative to the document (<see cref="TerrainMaps"/>);
/// <see cref="TerrainData"/> reads them.
/// <para>
/// Reading checks the document against the embedded <c>Terrain/terrain.xsd</c> (an unknown element or attribute, a number that is not one, more than 8 layers or 2 splat maps are errors that say where), and then the
/// rules a schema cannot say: the sample count is a power of two plus one, the lowest height is below the highest, a map is a PNG file named relative to the document, and a layer's material is a <c>.wmat</c>. Every one
/// is a <see cref="ContentException"/> that names the file and says what is wrong.
/// </para>
/// </summary>
public sealed class TerrainAsset
{
    /// <summary>File extension for terrain documents.</summary>
    public const string Extension = ".wter";

    /// <summary>The largest document read, in bytes. A real one is a few hundred; a bigger one is refused rather than parsed.</summary>
    public const int MaxBytes = 64 * 1024;

    /// <summary>The most layers a terrain has: the weights of 4 are in each of the two splat maps.</summary>
    public const int MaxLayers = 8;

    /// <summary>The fewest heights along a side of a terrain.</summary>
    public const int MinSamples = 129;

    /// <summary>The most heights along a side of a terrain.</summary>
    public const int MaxSamples = 8193;

    /// <summary>The length of a side of a terrain that does not say, in metres.</summary>
    public const float DefaultSize = 256f;

    /// <summary>The heights along a side of a terrain that does not say.</summary>
    public const int DefaultSamples = 257;

    /// <summary>The height black stands for in the heightmap of a terrain that does not say, in metres.</summary>
    public const float DefaultMinHeight = -32f;

    /// <summary>The height white stands for in the heightmap of a terrain that does not say, in metres.</summary>
    public const float DefaultMaxHeight = 96f;

    private static readonly Lazy<SchemaSet> s_schema = new(() =>
    {
        using Stream stream = typeof(TerrainAsset).Assembly.GetManifestResourceStream(AssetFormats.Terrain.SchemaResource!) ?? throw new InvalidOperationException("The embedded schema of terrains is missing.");
        using var reader = new StreamReader(stream);
        var set = new SchemaSet();
        set.LoadText(reader.ReadToEnd(), "terrain.xsd");
        return set;
    });

    /// <summary>The <c>uid</c> of the document, or <see cref="AssetUid.None"/> when it has none yet (the importer gives it one).</summary>
    public AssetUid Uid { get; init; }

    /// <summary>The version of the format the document is written in, 1 when it does not say. This engine reads 1.</summary>
    public int Version { get; init; } = AssetFormats.Terrain.Version;

    /// <summary>The length of a side of the square of ground, in metres.</summary>
    public float Size { get; init; } = DefaultSize;

    /// <summary>The heights along a side: a power of two plus one, <see cref="MinSamples"/> to <see cref="MaxSamples"/>. The heightmap is this many pixels a side.</summary>
    public int Samples { get; init; } = DefaultSamples;

    /// <summary>The height in metres that the lowest value of the heightmap stands for.</summary>
    public float MinHeight { get; init; } = DefaultMinHeight;

    /// <summary>The height in metres that the highest value of the heightmap stands for; above <see cref="MinHeight"/>.</summary>
    public float MaxHeight { get; init; } = DefaultMaxHeight;

    /// <summary>The heightmap, a 16-bit grey PNG: its path as the document wrote it, relative to the document.</summary>
    public required string HeightsFile { get; init; }

    /// <summary>The splat maps as the document wrote them (the weights of layers 0 to 3, then of 4 to 7): none to two paths, relative to the document.</summary>
    public IReadOnlyList<string> SplatFiles { get; init; } = [];

    /// <summary>The map of holes as the document wrote it, relative to the document, or null when the terrain has none.</summary>
    public string? HolesFile { get; init; }

    /// <summary>The layers, in the order the weights of the splat maps are: none to <see cref="MaxLayers"/>.</summary>
    public IReadOnlyList<TerrainLayer> Layers { get; init; } = [];

    /// <summary>The metres between two neighbouring heights: <see cref="Size"/> over <see cref="Samples"/> - 1.</summary>
    public float CellSize => Size / (Samples - 1);

    /// <summary>The metres from the lowest height of the range to the highest.</summary>
    public float HeightRange => MaxHeight - MinHeight;

    /// <summary>The materials the layers name, each once, in order: what a pack has to hold for the terrain and what reloads it when one changes.</summary>
    public IReadOnlyList<AssetRef> MaterialRefs => [.. Layers.Select(l => l.Material).Distinct()];

    /// <summary>Whether <paramref name="samples"/> is a number of heights along a side a terrain may have: a power of two plus one, <see cref="MinSamples"/> to <see cref="MaxSamples"/>.</summary>
    public static bool IsValidSamples(int samples) => samples is >= MinSamples and <= MaxSamples && System.Numerics.BitOperations.IsPow2(samples - 1);

    /// <summary>
    /// The terrain a new <c>.wter</c> file starts as: 256 metres square, 257 heights a side, heights from -32 to 96 metres, no layers, and the maps named after <paramref name="stem"/> (<c>stem.heights.png</c>, in the same folder).
    /// What the editor's Create, Terrain writes (with a flat heightmap at height 0: <see cref="TerrainData.Flat"/>).
    /// </summary>
    /// <param name="uid">The identity the document gets.</param>
    /// <param name="stem">The file name of the document without its extension; the heightmap is <c>stem.heights.png</c> beside the document, so it is a file name, not a path.</param>
    public static TerrainAsset Starter(AssetUid uid, string stem = "terrain")
    {
        ArgumentException.ThrowIfNullOrEmpty(stem);
        return new TerrainAsset { Uid = uid, HeightsFile = stem + TerrainMaps.HeightsSuffix };
    }

    /// <summary>The same document with other maps: the splat maps and the map of holes it names (what a terrain that is painted on for the first time gets).</summary>
    /// <param name="splats">The splat map files, none to two.</param>
    /// <param name="holes">The map of holes, or null.</param>
    public TerrainAsset With(IReadOnlyList<string> splats, string? holes) => new()
    {
        Uid = Uid,
        Version = Version,
        Size = Size,
        Samples = Samples,
        MinHeight = MinHeight,
        MaxHeight = MaxHeight,
        HeightsFile = HeightsFile,
        SplatFiles = [.. splats],
        HolesFile = holes,
        Layers = Layers,
    };

    // ---- Reading --------------------------------------------------------------------------------------------------------------------

    /// <summary>Reads the terrain at <paramref name="path"/>, text or cooked, never reading more than <see cref="MaxBytes"/> of it.</summary>
    /// <exception cref="ContentException">The file is too big, not a terrain, or breaks a rule of the format.</exception>
    /// <exception cref="FileNotFoundException">No source has the file.</exception>
    public static TerrainAsset Load(VirtualFileSystem files, string path)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(path);
        using Stream stream = files.OpenRead(path);
        if (stream.CanSeek && stream.Length > MaxBytes)
        {
            throw TooBig(path);
        }

        using var copy = new MemoryStream();
        byte[] chunk = new byte[16 * 1024];
        int read;
        while ((read = stream.Read(chunk)) > 0)
        {
            if (copy.Length + read > MaxBytes)
            {
                throw TooBig(path);
            }

            copy.Write(chunk, 0, read);
        }

        return Parse(copy.GetBuffer().AsSpan(0, (int)copy.Length), path);
    }

    /// <summary>Reads the terrain in <paramref name="text"/>; <paramref name="origin"/> names it in errors.</summary>
    /// <exception cref="ContentException">The text is too long, not a terrain, or breaks a rule of the format.</exception>
    public static TerrainAsset Parse(string text, string origin)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(origin);
        if (text.Length > MaxBytes)
        {
            throw TooBig(origin);
        }

        return Parse(Encoding.UTF8.GetBytes(text), origin);
    }

    /// <summary>Reads the terrain in <paramref name="bytes"/>: UTF-8 text (with or without a byte order mark), or cooked XML as a shipped pack holds it.</summary>
    /// <param name="bytes">The file's bytes.</param>
    /// <param name="origin">The path to name in errors.</param>
    /// <exception cref="ContentException">The bytes are too many, not well-formed or damaged, not a terrain, or break a rule of the format (the message says which and where).</exception>
    public static TerrainAsset Parse(ReadOnlySpan<byte> bytes, string origin)
    {
        ArgumentNullException.ThrowIfNull(origin);
        if (bytes.Length > MaxBytes)
        {
            throw TooBig(origin);
        }

        AuthoredDocument document;
        try
        {
            document = AuthoredDocument.Read(bytes, AssetFormats.Terrain, origin, s_schema.Value);
        }
        catch (FormatException e)
        {
            throw new ContentException(e.Message, e);
        }

        XmlNode root = document.Root;
        float size = Number(root, "size", DefaultSize, origin);
        int samples = root.Attribute("samples") is { } samplesText ? int.Parse(samplesText.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture) : DefaultSamples;
        float min = Number(root, "minHeight", DefaultMinHeight, origin);
        float max = Number(root, "maxHeight", DefaultMaxHeight, origin);
        if (!IsValidSamples(samples))
        {
            throw new ContentException($"{origin} (line {root.Line}): samples is {samples}, which is not a power of two plus one from {MinSamples} to {MaxSamples} (129, 257, 513, 1025, 2049, 4097 or 8193).");
        }

        if (min >= max)
        {
            throw new ContentException($"{origin} (line {root.Line}): minHeight ({Text(min)}) is not below maxHeight ({Text(max)}).");
        }

        string heights = "";
        var splats = new List<string>();
        string? holes = null;
        var layers = new List<TerrainLayer>();
        foreach (XmlNode child in root.Children)
        {
            switch (child.Name)
            {
                case "Heights":
                    heights = MapFile(child, origin);
                    break;
                case "Splat":
                    splats.Add(MapFile(child, origin));
                    break;
                case "Holes":
                    holes = MapFile(child, origin);
                    break;
                case "Layer":
                    layers.Add(ReadLayer(child, origin));
                    break;
            }
        }

        if (heights.Length == 0)
        {
            throw new ContentException($"{origin}: a terrain has a <Heights file=\"...\"/>: the PNG its heights are in.");
        }

        return new TerrainAsset
        {
            Uid = document.Uid,
            Version = document.Version == 0 ? AssetFormats.Terrain.Version : document.Version,
            Size = size,
            Samples = samples,
            MinHeight = min,
            MaxHeight = max,
            HeightsFile = heights,
            SplatFiles = splats,
            HolesFile = holes,
            Layers = layers,
        };
    }

    private static ContentException TooBig(string origin) => new($"{origin}: the terrain is larger than the {MaxBytes / 1024} KB allowed.");

    // The schema checked the text is a number in range; this only makes the value a float and refuses a number the float cannot hold.
    private static float Number(XmlNode node, string name, float fallback, string origin)
    {
        if (node.Attribute(name) is not { } text)
        {
            return fallback;
        }

        float number = (float)double.Parse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture);
        return float.IsFinite(number) ? number : throw new ContentException($"{origin} (line {node.Line}): '{text.Trim()}' in {name} is too large for a number.");
    }

    // A map is a PNG file the document names relative to itself: not a path with a scheme (res://...) or from the root, and not another kind of file.
    private static string MapFile(XmlNode node, string origin)
    {
        string file = node.Attribute("file")!.Trim().Replace('\\', '/');
        if (file.Length == 0 || file.StartsWith('/') || VfsPath.IsVirtual(file) || file.Contains(':', StringComparison.Ordinal))
        {
            throw new ContentException($"{origin} (line {node.Line}): the file of <{node.Name}> is '{file}', which is not a path relative to the terrain's file (maps/hills.heights.png).");
        }

        if (!file.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
        {
            throw new ContentException($"{origin} (line {node.Line}): the file of <{node.Name}> is '{file}', which is not a PNG file.");
        }

        return file;
    }

    private static TerrainLayer ReadLayer(XmlNode node, string origin)
    {
        string text = node.Attribute("material")!.Trim();
        if (!AssetRef.TryParse(text, out AssetRef material) || material.IsEmpty)
        {
            throw new ContentException($"{origin} (line {node.Line}): the material of a <Layer> is '{text}', which is not an asset reference (a path, a uid://, or path|uid://).");
        }

        if (material.HasPath && !AssetFormats.Material.Matches(material.Path))
        {
            throw new ContentException($"{origin} (line {node.Line}): the material of a <Layer> is '{text}', which is not the kind of file it should be (a {AssetFormats.Material.Extension} material).");
        }

        return new TerrainLayer(material, Number(node, "tiling", TerrainLayer.DefaultTiling, origin));
    }

    /// <summary>The path of the map <paramref name="file"/> that the terrain document at <paramref name="terrainPath"/> names: relative to the document, as a normalized virtual path.</summary>
    /// <param name="terrainPath">The virtual path of the <c>.wter</c> file.</param>
    /// <param name="file">A file as the document wrote it (<see cref="HeightsFile"/>, <see cref="SplatFiles"/>, <see cref="HolesFile"/>).</param>
    public static string MapPath(string terrainPath, string file)
    {
        ArgumentNullException.ThrowIfNull(terrainPath);
        ArgumentNullException.ThrowIfNull(file);
        return VfsPath.Normalize(VfsPath.Combine(VfsPath.DirectoryOf(VfsPath.Normalize(terrainPath)), file));
    }

    /// <summary>Every map file the document names, as virtual paths (heights, splats, holes): what has to be packed with it and what a change reloads it for.</summary>
    /// <param name="terrainPath">The virtual path of the <c>.wter</c> file.</param>
    public IReadOnlyList<string> MapPaths(string terrainPath) =>
        [.. new[] { HeightsFile }.Concat(SplatFiles).Concat(HolesFile is null ? [] : [HolesFile]).Select(f => MapPath(terrainPath, f)).Distinct(StringComparer.Ordinal)];

    // ---- Writing --------------------------------------------------------------------------------------------------------------------

    /// <summary>The document as XML elements, the form <see cref="ToXml"/> writes and <see cref="Parse(string, string)"/> reads back: an attribute that has its default is left out.</summary>
    public XmlNode ToNode()
    {
        var root = new XmlNode(AssetFormats.Terrain.RootElement!);
        root.SetAttribute("version", Version.ToString(CultureInfo.InvariantCulture));
        if (!Uid.IsNone)
        {
            root.SetAttribute("uid", Uid.ToString());
        }

        if (Size != DefaultSize)
        {
            root.SetAttribute("size", Text(Size));
        }

        if (Samples != DefaultSamples)
        {
            root.SetAttribute("samples", Samples.ToString(CultureInfo.InvariantCulture));
        }

        if (MinHeight != DefaultMinHeight)
        {
            root.SetAttribute("minHeight", Text(MinHeight));
        }

        if (MaxHeight != DefaultMaxHeight)
        {
            root.SetAttribute("maxHeight", Text(MaxHeight));
        }

        root.Children.Add(MapNode("Heights", HeightsFile));
        foreach (string splat in SplatFiles)
        {
            root.Children.Add(MapNode("Splat", splat));
        }

        if (HolesFile is not null)
        {
            root.Children.Add(MapNode("Holes", HolesFile));
        }

        foreach (TerrainLayer layer in Layers)
        {
            var node = new XmlNode("Layer");
            node.SetAttribute("material", layer.Material.ToString());
            if (layer.Tiling != TerrainLayer.DefaultTiling)
            {
                node.SetAttribute("tiling", Text(layer.Tiling));
            }

            root.Children.Add(node);
        }

        return root;
    }

    /// <summary>The document as text, ready to be saved as a <c>.wter</c> file. It reads back as the same terrain.</summary>
    public string ToXml() => ToNode().ToXml();

    private static XmlNode MapNode(string name, string file)
    {
        var node = new XmlNode(name);
        node.SetAttribute("file", file);
        return node;
    }

    private static string Text(float value) => value.ToString("R", CultureInfo.InvariantCulture);
}
