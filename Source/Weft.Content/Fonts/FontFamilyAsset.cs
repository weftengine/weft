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

namespace Weft.Content.Fonts;

/// <summary>The weight of a font face: the two the UI chooses between (<c>font-weight: bold</c>).</summary>
public enum FontWeight
{
    /// <summary>The regular weight.</summary>
    Regular,

    /// <summary>Bold.</summary>
    Bold,
}

/// <summary>The style of a font face.</summary>
public enum FontStyle
{
    /// <summary>Upright.</summary>
    Normal,

    /// <summary>Italic.</summary>
    Italic,
}

/// <summary>One font file of a family.</summary>
/// <param name="Weight">The weight the face is used for.</param>
/// <param name="Style">The style the face is used for.</param>
/// <param name="File">The <c>.ttf</c> or <c>.otf</c> file, as a reference that follows it when it is moved.</param>
public readonly record struct FontFace(FontWeight Weight, FontStyle Style, AssetRef File);

/// <summary>
/// A font family document (<c>.wfnt</c>): the name documents use in <c>font-family</c>, its faces (a font file for each weight and style it has) and the fallbacks, in order, that are tried for a character the
/// faces do not have, with the identity and the version every authored document has. The font files are asset references, so a rename or a move of one rewrites the document. A fallback is another family
/// (a <c>.wfnt</c>) or a font file. A family refers to other documents, so a cycle or a chain that is too long can only be found with the files: <see cref="FontFamilies.Resolve"/> refuses them.
/// <para>
/// Read with <see cref="Parse(ReadOnlySpan{byte}, string)"/> or <see cref="Load"/>, which check the document against the embedded <c>Fonts/font.xsd</c> and the rules a schema cannot say (the kind of file each
/// reference names, one face for a weight and a style, a name that RCSS can carry), and refuse hostile input: more than <see cref="MaxBytes"/>, more faces or fallbacks than the schema allows, control characters.
/// </para>
/// </summary>
public sealed class FontFamilyAsset
{
    /// <summary>The largest document read, in bytes.</summary>
    public const int MaxBytes = 64 * 1024;

    /// <summary>The most faces a family has: regular and bold, each upright and italic.</summary>
    public const int MaxFaces = 4;

    /// <summary>The most fallbacks a family names.</summary>
    public const int MaxFallbacks = 16;

    /// <summary>The longest family name, in characters.</summary>
    public const int MaxNameLength = 64;

    private static readonly Lazy<SchemaSet> s_schema = new(() =>
    {
        using Stream stream = typeof(FontFamilyAsset).Assembly.GetManifestResourceStream(AssetFormats.FontFamily.SchemaResource!) ?? throw new InvalidOperationException("The embedded schema of font families is missing.");
        using var reader = new StreamReader(stream);
        var set = new SchemaSet();
        set.LoadText(reader.ReadToEnd(), "font.xsd");
        return set;
    });

    /// <summary>A family called <paramref name="name"/> with <paramref name="faces"/> and the fallbacks <paramref name="fallbacks"/>, in the order given.</summary>
    /// <param name="name">The family name (<see cref="IsValidName"/>).</param>
    /// <param name="faces">One to <see cref="MaxFaces"/> faces, each weight and style at most once, each a <c>.ttf</c> or <c>.otf</c> file.</param>
    /// <param name="fallbacks">At most <see cref="MaxFallbacks"/> references to a <c>.wfnt</c>, <c>.ttf</c> or <c>.otf</c> file.</param>
    /// <exception cref="ArgumentException">A rule above is broken.</exception>
    public FontFamilyAsset(string name, IEnumerable<FontFace> faces, IEnumerable<AssetRef>? fallbacks = null)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(faces);
        if (!IsValidName(name))
        {
            throw new ArgumentException($"'{Shorten(name)}' is not a family name: letters and digits of any script, then also spaces, underscores, dots, plus signs and hyphens, at most {MaxNameLength} characters, none at the start or end that is a space.");
        }

        Faces = [.. faces];
        Fallbacks = [.. fallbacks ?? []];
        if (Faces.Count == 0)
        {
            throw new ArgumentException("a family needs at least one face.");
        }

        if (Faces.Count > MaxFaces)
        {
            throw new ArgumentException($"the family has {Faces.Count} faces, more than the {MaxFaces} allowed.");
        }

        if (Fallbacks.Count > MaxFallbacks)
        {
            throw new ArgumentException($"the family has {Fallbacks.Count} fallbacks, more than the {MaxFallbacks} allowed.");
        }

        var seen = new HashSet<(FontWeight, FontStyle)>();
        foreach (FontFace face in Faces)
        {
            CheckRef(face.File, "a face's file", IsFontFile, "a " + AssetFormats.Ttf.Extension + " or " + AssetFormats.Otf.Extension + " font");
            if (!seen.Add((face.Weight, face.Style)))
            {
                throw new ArgumentException($"two faces are {Describe(face.Weight, face.Style)}: a weight and a style have one face.");
            }
        }

        foreach (AssetRef fallback in Fallbacks)
        {
            CheckRef(fallback, "a fallback", r => IsFontFile(r) || IsFamily(r), "a " + AssetFormats.FontFamily.Extension + " family or a " + AssetFormats.Ttf.Extension + " or " + AssetFormats.Otf.Extension + " font");
        }

        Name = name;
    }

    /// <summary>The <c>uid</c> of the document, or <see cref="AssetUid.None"/> when it has none yet (the importer gives it one).</summary>
    public AssetUid Uid { get; init; }

    /// <summary>The version of the format the document is written in, 1 when it does not say. This engine reads 1.</summary>
    public int Version { get; init; } = AssetFormats.FontFamily.Version;

    /// <summary>The name documents write in <c>font-family</c>.</summary>
    public string Name { get; }

    /// <summary>The faces, in the order of the document.</summary>
    public IReadOnlyList<FontFace> Faces { get; }

    /// <summary>The fallbacks for a character the faces do not have, in the order they are tried: references to a <c>.wfnt</c> family or to a font file.</summary>
    public IReadOnlyList<AssetRef> Fallbacks { get; }

    /// <summary>Whether <paramref name="name"/> is a family name: 1 to <see cref="MaxNameLength"/> letters and digits (of any script), spaces, underscores, dots, plus signs and hyphens, not starting or ending with a space.</summary>
    public static bool IsValidName(string name)
    {
        if (name.Length is 0 or > MaxNameLength || name[0] == ' ' || name[^1] == ' ')
        {
            return false;
        }

        return name.All(c => char.IsLetterOrDigit(c) || c is ' ' or '_' or '.' or '+' or '-');
    }

    internal static bool IsFontFile(AssetRef reference) => !reference.HasPath || AssetFormats.Ttf.Matches(reference.Path) || AssetFormats.Otf.Matches(reference.Path);

    internal static bool IsFamily(AssetRef reference) => !reference.HasPath || AssetFormats.FontFamily.Matches(reference.Path);

    private static void CheckRef(AssetRef reference, string what, Func<AssetRef, bool> accepts, string expected)
    {
        if (reference.IsEmpty)
        {
            throw new ArgumentException($"{what} is empty.");
        }

        if (!accepts(reference))
        {
            throw new ArgumentException($"{what} is '{Shorten(reference.ToString())}', which is not the kind of file it should be ({expected}).");
        }
    }

    private static string Describe(FontWeight weight, FontStyle style) => $"{(weight == FontWeight.Bold ? "bold" : "regular")} {(style == FontStyle.Italic ? "italic" : "normal")}";

    private static string Shorten(string text) => (text.Length <= 40 ? text : text[..40] + "...").Replace('\n', ' ').Replace('\r', ' ');

    // ---- Reading ------------------------------------------------------------------------------------------------------------------

    /// <summary>Reads the family at <paramref name="path"/>, text or cooked, never reading more than <see cref="MaxBytes"/> of it.</summary>
    /// <exception cref="ContentException">The file is too big, not a font family, or breaks a rule of the format.</exception>
    /// <exception cref="FileNotFoundException">No source has the file.</exception>
    public static FontFamilyAsset Load(VirtualFileSystem files, string path)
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

    /// <summary>Reads the family in <paramref name="text"/>; <paramref name="origin"/> names it in errors.</summary>
    /// <exception cref="ContentException">The text is too long, not a font family, or breaks a rule of the format.</exception>
    public static FontFamilyAsset Parse(string text, string origin)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > MaxBytes)
        {
            throw TooBig(origin);
        }

        return Parse(Encoding.UTF8.GetBytes(text), origin);
    }

    /// <summary>Reads the family in <paramref name="bytes"/>: UTF-8 text (with or without a byte order mark), or cooked XML as a shipped pack holds it.</summary>
    /// <param name="bytes">The file's bytes.</param>
    /// <param name="origin">The path to name in errors.</param>
    /// <exception cref="ContentException">The bytes are too many, not well-formed or damaged, not a font family, or break a rule of the format (the message says which and where).</exception>
    public static FontFamilyAsset Parse(ReadOnlySpan<byte> bytes, string origin)
    {
        ArgumentNullException.ThrowIfNull(origin);
        if (bytes.Length > MaxBytes)
        {
            throw TooBig(origin);
        }

        AuthoredDocument document;
        try
        {
            document = AuthoredDocument.Read(bytes, AssetFormats.FontFamily, origin, s_schema.Value);
        }
        catch (FormatException e)
        {
            throw new ContentException(e.Message, e);
        }

        XmlNode root = document.Root;
        var faces = new List<FontFace>(root.Children.Count);
        var fallbacks = new List<AssetRef>(root.Children.Count);
        var seen = new Dictionary<(FontWeight, FontStyle), int>();
        foreach (XmlNode node in root.Children)
        {
            string text = node.Attribute(node.Name == "Face" ? "file" : "ref") ?? "";
            if (!AssetRef.TryParse(text, out AssetRef reference) || reference.IsEmpty)
            {
                throw new ContentException($"{origin} (line {node.Line}): '{Shorten(text)}' is not an asset reference (a path, a uid://, or path|uid://).");
            }

            if (node.Name == "Face")
            {
                var weight = node.Attribute("weight") == "bold" ? FontWeight.Bold : FontWeight.Regular;
                var style = node.Attribute("style") == "italic" ? FontStyle.Italic : FontStyle.Normal;
                if (!seen.TryAdd((weight, style), node.Line))
                {
                    throw new ContentException($"{origin} (line {node.Line}): two faces are {Describe(weight, style)} (the first is on line {seen[(weight, style)]}): a weight and a style have one face.");
                }

                if (!IsFontFile(reference))
                {
                    throw new ContentException($"{origin} (line {node.Line}): the face's file is '{Shorten(text)}', which is not the kind of file it should be (a {AssetFormats.Ttf.Extension} or {AssetFormats.Otf.Extension} font).");
                }

                faces.Add(new FontFace(weight, style, reference));
            }
            else
            {
                if (!IsFontFile(reference) && !IsFamily(reference))
                {
                    throw new ContentException($"{origin} (line {node.Line}): the fallback is '{Shorten(text)}', which is not the kind of file it should be (a {AssetFormats.FontFamily.Extension} family or a {AssetFormats.Ttf.Extension} or {AssetFormats.Otf.Extension} font).");
                }

                fallbacks.Add(reference);
            }
        }

        try
        {
            return new FontFamilyAsset(root.Attribute("name") ?? "", faces, fallbacks) { Uid = document.Uid, Version = document.Version == 0 ? AssetFormats.FontFamily.Version : document.Version };
        }
        catch (ArgumentException e)
        {
            throw new ContentException($"{origin}: {e.Message}", e);
        }
    }

    private static ContentException TooBig(string origin) => new($"{origin}: the font family is larger than the {MaxBytes / 1024} KB allowed.");

    // ---- Writing ------------------------------------------------------------------------------------------------------------------

    /// <summary>The document as XML elements, the form <see cref="ToXml"/> writes and <see cref="Parse(string, string)"/> reads back.</summary>
    public XmlNode ToNode()
    {
        var root = new XmlNode(AssetFormats.FontFamily.RootElement!);
        root.SetAttribute("version", Version.ToString(CultureInfo.InvariantCulture));
        if (!Uid.IsNone)
        {
            root.SetAttribute("uid", Uid.ToString());
        }

        root.SetAttribute("name", Name);
        foreach (FontFace face in Faces)
        {
            var node = new XmlNode("Face");
            node.SetAttribute("file", face.File.ToString());
            if (face.Weight == FontWeight.Bold)
            {
                node.SetAttribute("weight", "bold");
            }

            if (face.Style == FontStyle.Italic)
            {
                node.SetAttribute("style", "italic");
            }

            root.Children.Add(node);
        }

        foreach (AssetRef fallback in Fallbacks)
        {
            var node = new XmlNode("Fallback");
            node.SetAttribute("ref", fallback.ToString());
            root.Children.Add(node);
        }

        return root;
    }

    /// <summary>The document as text, ready to be saved as a <c>.wfnt</c> file. It reads back as the same family.</summary>
    public string ToXml() => ToNode().ToXml();
}
