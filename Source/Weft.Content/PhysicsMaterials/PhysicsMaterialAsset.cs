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

namespace Weft.Content.PhysicsMaterials;

/// <summary>
/// A physics material document (<c>.wphy</c>) as it is written: the friction, restitution and density of a surface, a <see cref="Surface"/> name for gameplay lookups (footsteps, impact effects), and optionally a
/// <see cref="Parent"/> material that this one changes. It says only what the file says, so a child lists only what it overrides; <see cref="Resolve"/> lays the chain of parents under it and gives the whole
/// material. A body takes the values when it is made: see <c>BodyDesc.Material</c> in <c>Weft.Physics</c>, which reads plain numbers so that the physics library does not need the content library.
/// <para>
/// Read with <see cref="Parse(ReadOnlySpan{byte}, string)"/> or <see cref="Load"/>, which check the document against the embedded <c>PhysicsMaterials/phys.xsd</c> and the rules a schema cannot say (a reference names
/// the kind of file it should), and refuse hostile input: more than <see cref="MaxBytes"/>, a chain of parents longer than <see cref="MaxParentDepth"/> or one that loops.
/// </para>
/// </summary>
public sealed record PhysicsMaterialAsset
{
    /// <summary>The largest document read, in bytes. A real one is a hundred; a bigger one is refused rather than parsed.</summary>
    public const int MaxBytes = 64 * 1024;

    /// <summary>The most parents a material may have above it: its parent, that one's parent, and so on.</summary>
    public const int MaxParentDepth = 8;

    /// <summary>The friction of a material that no document of its chain sets: the same as the physics library's default for a body.</summary>
    public const float DefaultFriction = 0.5f;

    /// <summary>The largest friction allowed.</summary>
    public const float MaxFriction = 10f;

    /// <summary>The restitution of a material that no document of its chain sets.</summary>
    public const float DefaultRestitution = 0f;

    /// <summary>The density, in kilograms per cubic meter, of a material that no document of its chain sets (water).</summary>
    public const float DefaultDensity = 1000f;

    /// <summary>The largest density allowed, in kilograms per cubic meter.</summary>
    public const float MaxDensity = 100000f;

    /// <summary>The most characters a surface name has.</summary>
    public const int MaxSurfaceLength = 64;

    private static readonly Lazy<SchemaSet> s_schema = new(() =>
    {
        using Stream stream = typeof(PhysicsMaterialAsset).Assembly.GetManifestResourceStream(AssetFormats.PhysicsMaterial.SchemaResource!) ?? throw new InvalidOperationException("The embedded schema of physics materials is missing.");
        using var reader = new StreamReader(stream);
        var set = new SchemaSet();
        set.LoadText(reader.ReadToEnd(), "phys.xsd");
        return set;
    });

    /// <summary>The <c>uid</c> of the document, or <see cref="AssetUid.None"/> when it has none yet (the importer gives it one).</summary>
    public AssetUid Uid { get; init; }

    /// <summary>The version of the format the document is written in, 1 when it does not say. This engine reads 1.</summary>
    public int Version { get; init; } = AssetFormats.PhysicsMaterial.Version;

    /// <summary>The material this one is an instance of, a <c>.wphy</c> asset, or the empty reference.</summary>
    public AssetRef Parent { get; init; }

    /// <summary>The friction, 0 to <see cref="MaxFriction"/>, or null when the document leaves it to its parent (and, at the top, to <see cref="DefaultFriction"/>).</summary>
    public float? Friction { get; init; }

    /// <summary>The restitution, 0 to 1, or null when the document leaves it to its parent (and, at the top, to <see cref="DefaultRestitution"/>).</summary>
    public float? Restitution { get; init; }

    /// <summary>The density in kilograms per cubic meter, above 0 and at most <see cref="MaxDensity"/>, or null when the document leaves it to its parent (and, at the top, to <see cref="DefaultDensity"/>).</summary>
    public float? Density { get; init; }

    /// <summary>The name a game looks the surface up by, or null when the document leaves it to its parent (and, at the top, to none).</summary>
    public string? Surface { get; init; }

    // ---- Reading ------------------------------------------------------------------------------------------------------------------

    /// <summary>Reads the material at <paramref name="path"/>, text or cooked, never reading more than <see cref="MaxBytes"/> of it.</summary>
    /// <exception cref="ContentException">The file is too big, not a physics material, or breaks a rule of the format.</exception>
    /// <exception cref="FileNotFoundException">No source has the file.</exception>
    public static PhysicsMaterialAsset Load(VirtualFileSystem files, string path)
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

    /// <summary>Reads the material in <paramref name="text"/>; <paramref name="origin"/> names it in errors.</summary>
    /// <exception cref="ContentException">The text is too long, not a physics material, or breaks a rule of the format.</exception>
    public static PhysicsMaterialAsset Parse(string text, string origin)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > MaxBytes)
        {
            throw TooBig(origin);
        }

        return Parse(Encoding.UTF8.GetBytes(text), origin);
    }

    /// <summary>Reads the material in <paramref name="bytes"/>: UTF-8 text (with or without a byte order mark), or cooked XML as a shipped pack holds it.</summary>
    /// <param name="bytes">The file's bytes.</param>
    /// <param name="origin">The path to name in errors.</param>
    /// <exception cref="ContentException">The bytes are too many, not well-formed or damaged, not a physics material, or break a rule of the format (the message says which and where).</exception>
    public static PhysicsMaterialAsset Parse(ReadOnlySpan<byte> bytes, string origin)
    {
        ArgumentNullException.ThrowIfNull(origin);
        if (bytes.Length > MaxBytes)
        {
            throw TooBig(origin);
        }

        AuthoredDocument document;
        try
        {
            document = AuthoredDocument.Read(bytes, AssetFormats.PhysicsMaterial, origin, s_schema.Value);
        }
        catch (FormatException e)
        {
            throw new ContentException(e.Message, e);
        }

        XmlNode root = document.Root;
        AssetRef parent = default;
        if (root.HasAttribute("parent"))
        {
            string text = root.Attribute("parent")!;
            if (!AssetRef.TryParse(text, out parent) || parent.IsEmpty)
            {
                throw new ContentException($"{origin} (line {root.Line}): the parent is '{text}', which is not an asset reference (a path, a uid://, or path|uid://).");
            }

            if (parent.HasPath && !AssetFormats.PhysicsMaterial.Matches(parent.Path))
            {
                throw new ContentException($"{origin} (line {root.Line}): the parent is '{text}', which is not the kind of file it should be (a {AssetFormats.PhysicsMaterial.Extension} physics material).");
            }
        }

        return new PhysicsMaterialAsset
        {
            Uid = document.Uid,
            Version = document.Version == 0 ? AssetFormats.PhysicsMaterial.Version : document.Version,
            Parent = parent,
            Friction = Number(root, "friction", origin),
            Restitution = Number(root, "restitution", origin),
            Density = Number(root, "density", origin),
            Surface = root.Attribute("surface"),
        };
    }

    private static ContentException TooBig(string origin) => new($"{origin}: the physics material is larger than the {MaxBytes / 1024} KB allowed.");

    // The schema checked the text is a number in range; this only makes the value a float and refuses a number the float cannot hold.
    private static float? Number(XmlNode node, string name, string origin)
    {
        if (!node.HasAttribute(name))
        {
            return null;
        }

        string text = node.Attribute(name)!;
        float number = (float)double.Parse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture);
        return float.IsFinite(number) ? number : throw new ContentException($"{origin} (line {node.Line}): '{text.Trim()}' in {name} is too large for a number.");
    }

    // ---- Writing ------------------------------------------------------------------------------------------------------------------

    /// <summary>The document as XML elements, the form <see cref="ToXml"/> writes and <see cref="Parse(string, string)"/> reads back.</summary>
    public XmlNode ToNode()
    {
        var root = new XmlNode(AssetFormats.PhysicsMaterial.RootElement!);
        root.SetAttribute("version", Version.ToString(CultureInfo.InvariantCulture));
        if (!Uid.IsNone)
        {
            root.SetAttribute("uid", Uid.ToString());
        }

        if (!Parent.IsEmpty)
        {
            root.SetAttribute("parent", Parent.ToString());
        }

        if (Friction is { } friction)
        {
            root.SetAttribute("friction", Text(friction));
        }

        if (Restitution is { } restitution)
        {
            root.SetAttribute("restitution", Text(restitution));
        }

        if (Density is { } density)
        {
            root.SetAttribute("density", Text(density));
        }

        if (Surface is { } surface)
        {
            root.SetAttribute("surface", surface);
        }

        return root;
    }

    /// <summary>The document as text, ready to be saved as a <c>.wphy</c> file.</summary>
    public string ToXml() => ToNode().ToXml();

    private static string Text(float value) => value.ToString("R", CultureInfo.InvariantCulture);

    // ---- Resolving ----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The whole material: this document laid over its parent, that over its own, up to the top of the chain. A child overrides only what it sets; what it leaves out is the parent's, and at the top of the chain
    /// the defaults (<see cref="DefaultFriction"/>, <see cref="DefaultRestitution"/>, <see cref="DefaultDensity"/>, no surface).
    /// </summary>
    /// <param name="assets">Where the parents are found (by path, or by UID when their file moved).</param>
    /// <param name="path">Where this document is, as a virtual path: what a cycle through it is recognised by.</param>
    /// <exception cref="ContentException">A parent does not exist or is not a valid physics material, or the chain is longer than <see cref="MaxParentDepth"/> or comes back to a material it already went through.</exception>
    public ResolvedPhysicsMaterial Resolve(AssetDatabase assets, string path)
    {
        ArgumentNullException.ThrowIfNull(assets);
        ArgumentNullException.ThrowIfNull(path);
        if (!VfsPath.TryParse(path, out string own, out string? problem))
        {
            throw new ContentException($"'{path}' is not a valid path: {problem}.");
        }

        var chain = new List<(string Path, PhysicsMaterialAsset Material)> { (own, this) };
        var seen = new HashSet<string>(StringComparer.Ordinal) { own };
        PhysicsMaterialAsset current = this;
        while (!current.Parent.IsEmpty)
        {
            string from = chain[^1].Path;
            if (chain.Count > MaxParentDepth)
            {
                throw new ContentException($"{own}: more than {MaxParentDepth} parents deep (a chain that long is most likely a loop that got past the check): {string.Join(" -> ", chain.Select(c => c.Path))}.");
            }

            string parentPath = assets.Resolve(current.Parent) ?? throw new ContentException($"{from}: its parent {current.Parent} does not exist.");
            if (!seen.Add(parentPath))
            {
                throw new ContentException($"{own}: the parents go round in a circle: {string.Join(" -> ", chain.Select(c => c.Path))} -> {parentPath}.");
            }

            if (!AssetFormats.PhysicsMaterial.Matches(parentPath))
            {
                throw new ContentException($"{from}: its parent {parentPath} is not a {AssetFormats.PhysicsMaterial.Extension} file.");
            }

            current = Load(assets.Files, parentPath);
            chain.Add((parentPath, current));
        }

        float friction = DefaultFriction;
        float restitution = DefaultRestitution;
        float density = DefaultDensity;
        string surface = "";
        for (int i = chain.Count - 1; i >= 0; i--)
        {
            PhysicsMaterialAsset material = chain[i].Material;
            friction = material.Friction ?? friction;
            restitution = material.Restitution ?? restitution;
            density = material.Density ?? density;
            surface = material.Surface ?? surface;
        }

        return new ResolvedPhysicsMaterial(friction, restitution, density, surface, [.. chain.Select(c => c.Path)]);
    }
}

/// <summary>A physics material with its parents laid under it (<see cref="PhysicsMaterialAsset.Resolve"/>): every setting has a value.</summary>
/// <param name="Friction">How much the surface grips, 0 to 10.</param>
/// <param name="Restitution">How much of its speed a body keeps when it bounces, 0 to 1.</param>
/// <param name="Density">Kilograms per cubic meter.</param>
/// <param name="Surface">The name a game looks the surface up by; empty when the chain names none.</param>
/// <param name="Chain">The paths of the documents it was made from: the material itself first, its parent next, and so on to the top.</param>
public sealed record ResolvedPhysicsMaterial(float Friction, float Restitution, float Density, string Surface, IReadOnlyList<string> Chain);
