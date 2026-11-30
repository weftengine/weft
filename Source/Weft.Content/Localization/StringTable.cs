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

namespace Weft.Content.Localization;

/// <summary>
/// A string table document (<c>.wloc</c>): the strings of one language, with the identity and the version every authored document has. An entry is a <c>String</c> (one text) or a <c>Plural</c> (a text for each
/// plural category the language uses), has an id (the key a game asks for) and may carry a note for the translator. The table stores the texts as they are written; it does not choose a plural form for a number
/// (that is a rule of the language, and belongs to the code that shows text), and it does not fill placeholders in.
/// <para>
/// Read with <see cref="Parse(ReadOnlySpan{byte}, string)"/> or <see cref="Load"/>, which check the document against the embedded <c>Localization/loc.xsd</c> and the rules a schema cannot say (an id is
/// used once, a plural entry has an <c>other</c> form and the same placeholders in every form, the braces balance), and refuse hostile input: more than <see cref="MaxBytes"/>, more than <see cref="MaxEntries"/> entries,
/// ids, texts or notes that are too long, and control characters. Tables of one language from several packages are merged by <see cref="StringTables"/>.
/// </para>
/// </summary>
public sealed class StringTable
{
    /// <summary>The largest document read, in bytes.</summary>
    public const int MaxBytes = 8 << 20;

    /// <summary>The most entries a table has.</summary>
    public const int MaxEntries = 50_000;

    private static readonly Lazy<SchemaSet> s_schema = new(() =>
    {
        using Stream stream = typeof(StringTable).Assembly.GetManifestResourceStream(AssetFormats.Strings.SchemaResource!) ?? throw new InvalidOperationException("The embedded schema of string tables is missing.");
        using var reader = new StreamReader(stream);
        var set = new SchemaSet();
        set.LoadText(reader.ReadToEnd(), "loc.xsd");
        return set;
    });

    private readonly StringEntry[] _entries;
    private readonly Dictionary<string, int> _index;

    /// <summary>A table of <paramref name="language"/> with <paramref name="entries"/>, in the order given.</summary>
    /// <param name="language">The language tag (<see cref="IsValidLanguage"/>).</param>
    /// <param name="entries">The entries; no id twice, at most <see cref="MaxEntries"/>.</param>
    /// <exception cref="ArgumentException">The language is not a valid tag, an id is used twice or there are too many entries.</exception>
    public StringTable(string language, IEnumerable<StringEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(language);
        ArgumentNullException.ThrowIfNull(entries);
        if (!IsValidLanguage(language))
        {
            throw new ArgumentException($"'{StringText.Shorten(language)}' is not a language tag: a language in lower case, then optionally a script (Hans) and a region (BR or 419), as in fr, pt-BR, zh-Hans-CN.");
        }

        _entries = [.. entries];
        if (_entries.Length > MaxEntries)
        {
            throw new ArgumentException($"the table has {_entries.Length} entries, more than the {MaxEntries} allowed.");
        }

        _index = new Dictionary<string, int>(_entries.Length, StringComparer.Ordinal);
        for (int i = 0; i < _entries.Length; i++)
        {
            ArgumentNullException.ThrowIfNull(_entries[i]);
            if (!_index.TryAdd(_entries[i].Id, i))
            {
                throw new ArgumentException($"the id '{_entries[i].Id}' is used twice.");
            }
        }

        Language = language;
    }

    /// <summary>The <c>uid</c> of the document, or <see cref="AssetUid.None"/> when it has none yet (the importer gives it one).</summary>
    public AssetUid Uid { get; init; }

    /// <summary>The version of the format the document is written in, 1 when it does not say. This engine reads 1.</summary>
    public int Version { get; init; } = AssetFormats.Strings.Version;

    /// <summary>The language of the texts, as written in the document (<c>fr</c>, <c>pt-BR</c>, <c>zh-Hans</c>).</summary>
    public string Language { get; }

    /// <summary>The entries in the order of the document.</summary>
    public IReadOnlyList<StringEntry> Entries => _entries;

    /// <summary>The number of entries.</summary>
    public int Count => _entries.Length;

    /// <summary>The entry with <paramref name="id"/>, or null.</summary>
    public StringEntry? Find(string id) => _index.TryGetValue(id, out int at) ? _entries[at] : null;

    /// <summary>Whether the table has an entry with <paramref name="id"/>.</summary>
    public bool Contains(string id) => _index.ContainsKey(id);

    // ---- Languages ----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Whether <paramref name="tag"/> is a language tag the format accepts: the canonical form of a BCP 47 tag with a language (two or three lower case letters), optionally a script (a capital and three lower case
    /// letters) and optionally a region (two capitals or three digits): <c>fr</c>, <c>pt-BR</c>, <c>zh-Hans</c>, <c>zh-Hans-CN</c>, <c>es-419</c>. Variants, extensions and the underscore are not accepted.
    /// </summary>
    public static bool IsValidLanguage(string tag)
    {
        string[] parts = tag.Split('-');
        if (parts.Length > 3 || !IsLanguagePart(parts[0]))
        {
            return false;
        }

        int next = 1;
        if (next < parts.Length && IsScript(parts[next]))
        {
            next++;
        }

        if (next < parts.Length && IsRegion(parts[next]))
        {
            next++;
        }

        return next == parts.Length;
    }

    /// <summary>The language a regional or scripted tag is a kind of: <c>pt-BR</c> is <c>pt</c>, <c>zh-Hans-CN</c> is <c>zh-Hans</c>; null for a tag that is only a language.</summary>
    public static string? BaseLanguage(string tag)
    {
        int cut = tag.LastIndexOf('-');
        return cut < 0 ? null : tag[..cut];
    }

    private static bool IsLanguagePart(string part) => part.Length is 2 or 3 && part.All(c => c is >= 'a' and <= 'z');

    private static bool IsScript(string part) => part.Length == 4 && part[0] is >= 'A' and <= 'Z' && part.Skip(1).All(c => c is >= 'a' and <= 'z');

    private static bool IsRegion(string part) => part.Length == 2 ? part.All(c => c is >= 'A' and <= 'Z') : part.Length == 3 && part.All(c => c is >= '0' and <= '9');

    // ---- Reading ------------------------------------------------------------------------------------------------------------------

    /// <summary>Reads the table at <paramref name="path"/>, text or cooked, never reading more than <see cref="MaxBytes"/> of it.</summary>
    /// <exception cref="ContentException">The file is too big, not a string table, or breaks a rule of the format.</exception>
    /// <exception cref="FileNotFoundException">No source has the file.</exception>
    public static StringTable Load(VirtualFileSystem files, string path)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(path);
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

        return Parse(copy.GetBuffer().AsSpan(0, (int)copy.Length), path);
    }

    /// <summary>Reads the table in <paramref name="text"/>; <paramref name="origin"/> names it in errors.</summary>
    /// <exception cref="ContentException">The text is too long, not a string table, or breaks a rule of the format.</exception>
    public static StringTable Parse(string text, string origin)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > MaxBytes)
        {
            throw TooBig(origin);
        }

        return Parse(Encoding.UTF8.GetBytes(text), origin);
    }

    /// <summary>Reads the table in <paramref name="bytes"/>: UTF-8 text (with or without a byte order mark), or cooked XML as a shipped pack holds it.</summary>
    /// <param name="bytes">The file's bytes.</param>
    /// <param name="origin">The path to name in errors.</param>
    /// <exception cref="ContentException">The bytes are too many, not well-formed or damaged, not a string table, or break a rule of the format (the message says which and where).</exception>
    public static StringTable Parse(ReadOnlySpan<byte> bytes, string origin)
    {
        ArgumentNullException.ThrowIfNull(origin);
        if (bytes.Length > MaxBytes)
        {
            throw TooBig(origin);
        }

        AuthoredDocument document;
        try
        {
            document = AuthoredDocument.Read(bytes, AssetFormats.Strings, origin, s_schema.Value);
        }
        catch (FormatException e)
        {
            throw new ContentException(e.Message, e);
        }

        XmlNode root = document.Root;
        if (root.Children.Count > MaxEntries)
        {
            throw new ContentException($"{origin}: the table has {root.Children.Count} entries, more than the {MaxEntries} allowed.");
        }

        string language = root.Attribute("lang") ?? "";
        if (!IsValidLanguage(language))
        {
            throw new ContentException($"{origin}: '{StringText.Shorten(language)}' is not a language tag (a language in lower case, then optionally a script and a region, as in fr, pt-BR, zh-Hans-CN).");
        }

        var entries = new List<StringEntry>(root.Children.Count);
        var lines = new Dictionary<string, int>(root.Children.Count, StringComparer.Ordinal);
        foreach (XmlNode node in root.Children)
        {
            string id = node.Attribute("id") ?? "";
            StringEntry entry;
            try
            {
                entry = node.Name == "Plural" ? ReadPlural(node, id) : new StringEntry(id, node.Text.Trim(), node.Attribute("note") ?? "");
            }
            catch (ArgumentException e)
            {
                throw new ContentException($"{origin} (line {node.Line}): {e.Message}", e);
            }

            if (!lines.TryAdd(id, node.Line))
            {
                throw new ContentException($"{origin} (line {node.Line}): the id '{id}' is used twice (the first is on line {lines[id]}).");
            }

            entries.Add(entry);
        }

        return new StringTable(language, entries) { Uid = document.Uid, Version = document.Version == 0 ? AssetFormats.Strings.Version : document.Version };
    }

    private static StringEntry ReadPlural(XmlNode node, string id)
    {
        var forms = new List<PluralForm>(node.Children.Count);
        foreach (XmlNode form in node.Children)
        {
            string name = form.Attribute("category") ?? "";
            if (!StringEntry.TryParseCategory(name, out PluralCategory category))
            {
                throw new ArgumentException($"'{StringText.Shorten(name)}' is not a plural category (zero, one, two, few, many or other).");
            }

            forms.Add(new PluralForm(category, form.Text.Trim()));
        }

        return new StringEntry(id, forms, node.Attribute("note") ?? "");
    }

    private static ContentException TooBig(string origin) => new($"{origin}: the string table is larger than the {MaxBytes / (1024 * 1024)} MB allowed.");

    // ---- Writing ------------------------------------------------------------------------------------------------------------------

    /// <summary>The document as XML elements, the form <see cref="ToXml"/> writes and <see cref="Parse(string, string)"/> reads back.</summary>
    public XmlNode ToNode()
    {
        var root = new XmlNode(AssetFormats.Strings.RootElement!);
        root.SetAttribute("version", Version.ToString(CultureInfo.InvariantCulture));
        if (!Uid.IsNone)
        {
            root.SetAttribute("uid", Uid.ToString());
        }

        root.SetAttribute("lang", Language);
        foreach (StringEntry entry in _entries)
        {
            var node = new XmlNode(entry.IsPlural ? "Plural" : "String");
            node.SetAttribute("id", entry.Id);
            if (entry.Note.Length > 0)
            {
                node.SetAttribute("note", entry.Note);
            }

            if (entry.IsPlural)
            {
                foreach (PluralForm form in entry.Forms)
                {
                    var child = new XmlNode("Form") { Text = form.Text };
                    child.SetAttribute("category", StringEntry.CategoryName(form.Category));
                    node.Children.Add(child);
                }
            }
            else
            {
                node.Text = entry.Text;
            }

            root.Children.Add(node);
        }

        return root;
    }

    /// <summary>The document as text, ready to be saved as a <c>.wloc</c> file. It reads back as the same table.</summary>
    public string ToXml() => ToNode().ToXml();
}
