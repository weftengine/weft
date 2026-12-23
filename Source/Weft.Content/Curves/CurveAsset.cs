using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Xml;
using Weft.Core.Assets;
using Weft.Core.Numerics;

namespace Weft.Content.Curves;

/// <summary>
/// A curve document (<c>.wcur</c>): a <see cref="Weft.Core.Numerics.Curve"/> of one number over time, with the identity and the version every authored document has. The keys carry their time, value, in and out
/// tangents and the interpolation of the segment that leaves them; <c>preWrap</c> and <c>postWrap</c> say what the curve does outside its keys. A colour is three curves (one for each channel), which a script
/// reads with three <c>load_curve</c> calls.
/// <para>
/// Read with <see cref="Parse(ReadOnlySpan{byte}, string)"/> or <see cref="Load"/>, which check the document against the embedded <c>Curves/curve.xsd</c> and the rules a schema cannot say (times strictly
/// increase, every number is finite and fits a float), and refuse hostile input: more than <see cref="MaxBytes"/>, or more than <see cref="Weft.Core.Numerics.Curve.MaxKeys"/> keys.
/// </para>
/// </summary>
public sealed class CurveAsset
{
    /// <summary>The largest document read, in bytes. A document of the most keys is about 400 KB; a bigger one is refused rather than parsed.</summary>
    public const int MaxBytes = 1 << 20;

    private static readonly Lazy<SchemaSet> s_schema = new(() =>
    {
        using Stream stream = typeof(CurveAsset).Assembly.GetManifestResourceStream(AssetFormats.Curve.SchemaResource!) ?? throw new InvalidOperationException("The embedded schema of curves is missing.");
        using var reader = new StreamReader(stream);
        var set = new SchemaSet();
        set.LoadText(reader.ReadToEnd(), "curve.xsd");
        return set;
    });

    /// <summary>The <c>uid</c> of the document, or <see cref="AssetUid.None"/> when it has none yet (the importer gives it one).</summary>
    public AssetUid Uid { get; init; }

    /// <summary>The version of the format the document is written in, 1 when it does not say. This engine reads 1.</summary>
    public int Version { get; init; } = AssetFormats.Curve.Version;

    /// <summary>The curve the document describes.</summary>
    public required Curve Curve { get; init; }

    /// <summary>Reads the curve at <paramref name="path"/>, text or cooked, never reading more than <see cref="MaxBytes"/> of it.</summary>
    /// <exception cref="ContentException">The file is too big, not a curve, or breaks a rule of the format.</exception>
    /// <exception cref="FileNotFoundException">No source has the file.</exception>
    public static CurveAsset Load(VirtualFileSystem files, string path)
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

    /// <summary>Reads the curve in <paramref name="text"/>; <paramref name="origin"/> names it in errors.</summary>
    /// <exception cref="ContentException">The text is too long, not a curve, or breaks a rule of the format.</exception>
    public static CurveAsset Parse(string text, string origin)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > MaxBytes)
        {
            throw TooBig(origin);
        }

        return Parse(Encoding.UTF8.GetBytes(text), origin);
    }

    /// <summary>Reads the curve in <paramref name="bytes"/>: UTF-8 text (with or without a byte order mark), or cooked XML as a shipped pack holds it.</summary>
    /// <param name="bytes">The file's bytes.</param>
    /// <param name="origin">The path to name in errors.</param>
    /// <exception cref="ContentException">The bytes are too many, not well-formed or damaged, not a curve, or break a rule of the format (the message says which and where).</exception>
    public static CurveAsset Parse(ReadOnlySpan<byte> bytes, string origin)
    {
        ArgumentNullException.ThrowIfNull(origin);
        if (bytes.Length > MaxBytes)
        {
            throw TooBig(origin);
        }

        AuthoredDocument document;
        try
        {
            document = AuthoredDocument.Read(bytes, AssetFormats.Curve, origin, s_schema.Value);
        }
        catch (FormatException e)
        {
            throw new ContentException(e.Message, e);
        }

        return new CurveAsset { Uid = document.Uid, Version = document.Version == 0 ? AssetFormats.Curve.Version : document.Version, Curve = ReadCurve(document.Root, origin) };
    }

    /// <summary>
    /// Reads a curve from the <c>Key</c> children of <paramref name="node"/> (and its <c>preWrap</c> and <c>postWrap</c> attributes): what a <c>.wcur</c> holds, and what any other document that has curves inline (a particle
    /// effect's size over life) holds the same way. The document was checked against its schema already; this checks what a schema cannot say (times strictly increase, every number fits a float).
    /// </summary>
    /// <exception cref="ContentException">A key is not after the one before it, a number is too large, or the keys are not a curve.</exception>
    internal static Curve ReadCurve(XmlNode node, string origin)
    {
        var keys = new List<CurveKey>(node.Children.Count);
        foreach (XmlNode child in node.Children)
        {
            if (child.Name != "Key")
            {
                continue;
            }

            float time = Number(child, "time", origin);
            if (keys.Count > 0 && !(time > keys[^1].Time))
            {
                throw new ContentException($"{origin} (line {child.Line}): the key at time {Text(time)} is not after the key before it (time {Text(keys[^1].Time)}): times strictly increase.");
            }

            keys.Add(new CurveKey(
                time,
                Number(child, "value", origin),
                child.HasAttribute("in") ? Number(child, "in", origin) : 0,
                child.HasAttribute("out") ? Number(child, "out", origin) : 0,
                child.Attribute("interpolation") switch { "constant" => CurveInterpolation.Constant, "cubic" => CurveInterpolation.Cubic, _ => CurveInterpolation.Linear }));
        }

        try
        {
            return new Curve(keys, Wrap(node.Attribute("preWrap")), Wrap(node.Attribute("postWrap")));
        }
        catch (ArgumentException e)
        {
            throw new ContentException($"{origin}: {e.Message}", e);
        }
    }

    private static ContentException TooBig(string origin) => new($"{origin}: the curve is larger than the {MaxBytes / 1024} KB allowed.");

    // The schema already checked the text is a number; one that is too large for a float is not one a curve can hold.
    private static float Number(XmlNode node, string name, string origin)
    {
        string text = node.Attribute(name) ?? "";
        float number = (float)double.Parse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture);
        return float.IsFinite(number) ? number : throw new ContentException($"{origin} (line {node.Line}): '{text.Trim()}' in {name} is too large for a number.");
    }

    private static CurveWrap Wrap(string? text) => text switch { "loop" => CurveWrap.Loop, "pingpong" => CurveWrap.PingPong, _ => CurveWrap.Clamp };

    private static string Text(float value) => value.ToString("R", CultureInfo.InvariantCulture);

    /// <summary>The document as XML elements, the form <see cref="ToXml"/> writes and <see cref="Parse(string, string)"/> reads back.</summary>
    public XmlNode ToNode()
    {
        var root = new XmlNode(AssetFormats.Curve.RootElement!);
        root.SetAttribute("version", Version.ToString(CultureInfo.InvariantCulture));
        if (!Uid.IsNone)
        {
            root.SetAttribute("uid", Uid.ToString());
        }

        if (Curve.PreWrap != CurveWrap.Clamp)
        {
            root.SetAttribute("preWrap", WrapText(Curve.PreWrap));
        }

        if (Curve.PostWrap != CurveWrap.Clamp)
        {
            root.SetAttribute("postWrap", WrapText(Curve.PostWrap));
        }

        WriteKeys(Curve, root);
        return root;
    }

    /// <summary>Adds the keys of <paramref name="curve"/> to <paramref name="node"/> as <c>Key</c> children, the way <see cref="ReadCurve"/> reads them (a tangent that is 0 and an interpolation that is linear are left out).</summary>
    internal static void WriteKeys(Curve curve, XmlNode node)
    {
        foreach (CurveKey key in curve.Keys)
        {
            var child = new XmlNode("Key");
            child.SetAttribute("time", Text(key.Time));
            child.SetAttribute("value", Text(key.Value));
            if (key.InTangent != 0)
            {
                child.SetAttribute("in", Text(key.InTangent));
            }

            if (key.OutTangent != 0)
            {
                child.SetAttribute("out", Text(key.OutTangent));
            }

            if (key.Interpolation != CurveInterpolation.Linear)
            {
                child.SetAttribute("interpolation", key.Interpolation == CurveInterpolation.Constant ? "constant" : "cubic");
            }

            node.Children.Add(child);
        }
    }

    /// <summary>The document as text, ready to be saved as a <c>.wcur</c> file. It reads back as the same curve.</summary>
    public string ToXml() => ToNode().ToXml();

    private static string WrapText(CurveWrap wrap) => wrap == CurveWrap.Loop ? "loop" : "pingpong";
}
