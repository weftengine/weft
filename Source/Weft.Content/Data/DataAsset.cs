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

namespace Weft.Content.Data;

/// <summary>
/// A typed data record (<c>.wdat</c>): one asset with its own UID that holds one record of a type a package declares (an enemy's stats, a recipe). The root element is the type's name, and the
/// document is checked against the schema that declares that type, the same schemas that check <see cref="DefDatabase">definitions</see>; a document whose root names a type no schema declares is refused.
/// <para>
/// <c>version</c> and <c>uid</c> on the root belong to the document and are not seen by the type's schema, so a schema never declares them. Everything else is the type's: its attributes, its child elements,
/// its defaults. <see cref="Value"/> is what <see cref="SchemaSet.Decode"/> makes of it (numbers, booleans, text, vectors, lists and records, with the defaults filled in), and what a script's table is made from;
/// an attribute or element of the built-in schema type <c>assetref</c> holds an <see cref="AssetRef"/> and is rewritten when the asset it names moves, as the references in a scene or a material are.
/// </para>
/// <para>
/// Read with <see cref="Parse(ReadOnlySpan{byte}, string, SchemaSet?)"/> or <see cref="Load"/>, which refuse hostile input: a document of more than <see cref="MaxBytes"/>, with more than
/// <see cref="MaxElements"/> elements or nested more than <see cref="MaxDepth"/> deep. The type must decode to a record: a type that is a single value, or a list, is not a data asset.
/// </para>
/// </summary>
public sealed class DataAsset
{
    /// <summary>The largest document read, in bytes. A real one is a few kilobytes; a bigger one is refused rather than parsed.</summary>
    public const int MaxBytes = 1 << 20;

    /// <summary>The most elements (the root included) one document may hold.</summary>
    public const int MaxElements = 10_000;

    /// <summary>The most elements one may be nested in, the root included: what a script's table can hold.</summary>
    public const int MaxDepth = 16;

    private DataAsset(XmlNode node, DefRecord value, int version, AssetUid uid)
    {
        Node = node;
        Value = value;
        Version = version;
        Uid = uid;
    }

    /// <summary>The <c>uid</c> of the document, or <see cref="AssetUid.None"/> when it has none yet (the import gives it one).</summary>
    public AssetUid Uid { get; }

    /// <summary>The version of the format the document is written in, 1 when it does not say.</summary>
    public int Version { get; }

    /// <summary>The type of the record: the name of the root element.</summary>
    public string Type => Node.Name;

    /// <summary>The document as it was read: the root element with its <c>version</c> and <c>uid</c>, and everything the type says.</summary>
    public XmlNode Node { get; }

    /// <summary>The record decoded against its type's schema: its attributes and child elements by name, typed, with the defaults of what the document leaves out.</summary>
    public DefRecord Value { get; }

    // ---- Reading ------------------------------------------------------------------------------------------------------------------

    /// <summary>Reads the data asset at <paramref name="path"/>, text or cooked, never reading more than <see cref="MaxBytes"/> of it.</summary>
    /// <param name="files">Where the file is.</param>
    /// <param name="path">A virtual path.</param>
    /// <param name="schemas">The schemas of the packages, which declare the types.</param>
    /// <exception cref="ContentException">The file is too big, not a data asset, or of a type the schemas do not declare or do not match (the message says which and where).</exception>
    /// <exception cref="FileNotFoundException">No source has the file.</exception>
    public static DataAsset Load(VirtualFileSystem files, string path, SchemaSet? schemas)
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

        return Parse(copy.GetBuffer().AsSpan(0, (int)copy.Length), path, schemas);
    }

    /// <summary>Reads the data asset in <paramref name="text"/>; <paramref name="origin"/> names it in errors.</summary>
    /// <exception cref="ContentException">The text is too long, not a data asset, or of a type the schemas do not declare or do not match.</exception>
    public static DataAsset Parse(string text, string origin, SchemaSet? schemas)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > MaxBytes)
        {
            throw TooBig(origin);
        }

        return Parse(Encoding.UTF8.GetBytes(text), origin, schemas);
    }

    /// <summary>Reads the data asset in <paramref name="bytes"/>: UTF-8 text (with or without a byte order mark), or cooked XML as a shipped pack holds it.</summary>
    /// <param name="bytes">The file's bytes.</param>
    /// <param name="origin">The path to name in errors.</param>
    /// <param name="schemas">The schemas of the packages, which declare the types; none: no type can be checked and the document is refused.</param>
    /// <exception cref="ContentException">The bytes are too many, not well-formed or damaged, not a data asset, or the document is of a type the schemas do not declare or do not match (the message says which and where).</exception>
    public static DataAsset Parse(ReadOnlySpan<byte> bytes, string origin, SchemaSet? schemas)
    {
        ArgumentNullException.ThrowIfNull(origin);
        if (bytes.Length > MaxBytes)
        {
            throw TooBig(origin);
        }

        AuthoredDocument document;
        try
        {
            document = AuthoredDocument.Read(bytes, AssetFormats.Data, origin);
        }
        catch (FormatException e)
        {
            throw new ContentException(e.Message, e);
        }

        XmlNode root = document.Root;
        CheckSize(root, origin);
        if (schemas is null || !schemas.HasElement(root.Name))
        {
            throw new ContentException(schemas is null
                ? $"{origin}: no schemas are loaded, so the type <{root.Name}> cannot be checked."
                : $"{origin} (line {root.Line}): <{root.Name}> is not a type that the schemas of the packages declare.");
        }

        // The document's own attributes are not the type's: its schema is not asked to declare them.
        var typed = new XmlNode(root.Name, root.Line) { Origin = root.Origin, Text = root.Text };
        foreach (XmlProperty attribute in root.Attributes.Where(a => a.Name is not ("uid" or "version")))
        {
            typed.SetAttribute(attribute.Name, attribute.Value);
        }

        typed.Children.AddRange(root.Children);
        DecodeResult result = schemas.Decode(typed, origin);
        string[] errors = [.. result.Problems.Where(p => p.Severity == ProblemSeverity.Error).Select(p => p.ToString())];
        if (errors.Length > 0)
        {
            throw new ContentException($"the data record {origin} does not match its schema:{Environment.NewLine}{string.Join(Environment.NewLine, errors)}");
        }

        return result.Value is DefRecord record
            ? new DataAsset(root, record, document.Version == 0 ? AssetFormats.Data.Version : document.Version, document.Uid)
            : throw new ContentException($"{origin} (line {root.Line}): <{root.Name}> is not a record (its schema makes it {(result.Value is DefList ? "a list" : "a single value")}); a data asset holds a record.");
    }

    private static ContentException TooBig(string origin) => new($"{origin}: the data record is larger than the {MaxBytes / 1024} KB allowed.");

    // The parser allows 128 levels and 64 million characters; a record is small, and a script's table is shallow.
    private static void CheckSize(XmlNode root, string origin)
    {
        int count = 0;
        var pending = new Stack<(XmlNode Node, int Depth)>();
        pending.Push((root, 1));
        while (pending.Count > 0)
        {
            (XmlNode node, int depth) = pending.Pop();
            if (++count > MaxElements)
            {
                throw new ContentException($"{origin}: the data record has more than the {MaxElements} elements allowed.");
            }

            if (depth > MaxDepth)
            {
                throw new ContentException($"{origin} (line {node.Line}): the elements are nested more than the {MaxDepth} levels allowed.");
            }

            foreach (XmlNode child in node.Children)
            {
                pending.Push((child, depth + 1));
            }
        }
    }

    // ---- Writing ------------------------------------------------------------------------------------------------------------------

    /// <summary>The document as XML elements, as it was read (comments are not kept), with its version and UID: what <see cref="ToXml"/> writes.</summary>
    public XmlNode ToNode() => Node.Clone();

    /// <summary>The document as text, ready to be saved as a <c>.wdat</c> file. It reads back as the same record.</summary>
    public string ToXml() => Node.ToXml();

    /// <summary>A data asset of the type <paramref name="type"/> with the attributes and children of <paramref name="record"/> and a UID, checked as a read document is.</summary>
    /// <param name="record">The root element: its name is the type; <c>uid</c> and <c>version</c> are set or replaced from the other parameters.</param>
    /// <param name="schemas">The schemas that declare the type.</param>
    /// <param name="uid">The UID to give it, or <see cref="AssetUid.None"/> to leave it without (the import gives one).</param>
    /// <exception cref="ContentException">The record is not valid for its type.</exception>
    public static DataAsset From(XmlNode record, SchemaSet schemas, AssetUid uid = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(schemas);
        XmlNode root = record.Clone();
        root.SetAttribute("version", AssetFormats.Data.Version.ToString(CultureInfo.InvariantCulture));
        if (!uid.IsNone)
        {
            root.SetAttribute("uid", uid.ToString());
        }

        return Parse(root.ToXml(), root.Name + AssetFormats.Data.Extension, schemas);
    }
}
