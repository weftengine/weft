using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Xml;
using System.Xml.Linq;

namespace Weft.Content;

/// <summary>The elements of a COLLADA file (1.4 and 1.5), found by their names and ids, and the lists of numbers in them.</summary>
internal sealed class ColladaDocument
{
    /// <summary>Room for the deepest nodes (<see cref="ColladaScene"/>) and what is around and inside them. Building the tree of a file takes time that grows with the square of its depth.</summary>
    private const int MaxElementDepth = 600;

    // What a file may cost to read (see Spend): a file may refer to one part any number of times, which its size does not show.
    private const long FreeWork = 8_000_000;
    private const long WorkPerByte = 4;

    private const int MaxNameLength = 256;

    private readonly Dictionary<string, XElement> _ids = new(StringComparer.Ordinal);
    private readonly Dictionary<XElement, ColladaSource> _sources = [];
    private readonly Dictionary<XElement, float[]> _numbers = [];
    private readonly Dictionary<XElement, string[]> _names = [];
    private long _work;

    private ColladaDocument(string fileName, XElement root, long work)
    {
        _work = work;
        FileName = fileName;
        Root = root;
        foreach (XElement element in root.DescendantsAndSelf())
        {
            if (element.Attribute("id")?.Value is { Length: > 0 } id)
            {
                _ids.TryAdd(id, element);
            }
        }
    }

    public string FileName { get; }

    public XElement Root { get; }

    /// <exception cref="ContentException">The bytes are not a COLLADA document.</exception>
    public static ColladaDocument Parse(byte[] file, string fileName)
    {
        // A document type would let a file name others to read and entities that multiply: COLLADA has none.
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreComments = true, IgnoreProcessingInstructions = true };
        try
        {
            using (var first = new MemoryStream(file, writable: false))
            using (XmlReader check = XmlReader.Create(first, settings))
            {
                while (check.Read())
                {
                    if (check.Depth > MaxElementDepth)
                    {
                        throw new ContentException($"'{fileName}' is not a readable COLLADA file: its elements are more than {MaxElementDepth} deep.");
                    }
                }
            }

            using var stream = new MemoryStream(file, writable: false);
            using XmlReader reader = XmlReader.Create(stream, settings);
            XElement? root = XDocument.Load(reader).Root;
            if (root is null || root.Name.LocalName != "COLLADA")
            {
                throw new ContentException($"'{fileName}' is not a COLLADA file.");
            }

            return new ColladaDocument(fileName, root, FreeWork + (WorkPerByte * (long)file.Length));
        }
        catch (XmlException e)
        {
            throw new ContentException($"'{fileName}' is not a readable COLLADA file: {e.Message}", e);
        }
    }

    public ContentException Damaged(string why) => new($"'{FileName}' is not a readable COLLADA file: {why}");

    /// <summary>Counts <paramref name="units"/> (numbers copied, nodes or keys made) against what a file of this size may cost, and refuses the file that asks for more.</summary>
    public void Spend(long units)
    {
        if ((_work -= units) < 0)
        {
            throw Damaged("it uses the same parts so many times that reading it would take far more time and memory than a model of its size.");
        }
    }

    /// <summary>A name as the model keeps it: no longer than any real one, as it is written again for every copy of what has it.</summary>
    public static string Short(string name) => name.Length <= MaxNameLength ? name : name[..MaxNameLength];

    public static XElement? Child(XElement? element, string name) => element?.Elements().FirstOrDefault(e => e.Name.LocalName == name);

    public static IEnumerable<XElement> Children(XElement? element, string name) => element?.Elements().Where(e => e.Name.LocalName == name) ?? [];

    /// <summary>The elements called <paramref name="item"/> in every library called <paramref name="library"/>.</summary>
    public IEnumerable<XElement> Library(string library, string item) => Children(Root, library).SelectMany(l => Children(l, item));

    /// <summary>The element a local reference (<c>#id</c>) names; null when there is none.</summary>
    public XElement? Find(string? url) => url is { Length: > 1 } && url[0] == '#' ? _ids.GetValueOrDefault(url[1..]) : null;

    public XElement? FindId(string id) => _ids.GetValueOrDefault(id);

    /// <summary>The element a reference of <paramref name="element"/> names.</summary>
    public XElement Require(XElement element, string attribute)
    {
        string? url = element.Attribute(attribute)?.Value;
        return Find(url) ?? throw Damaged($"<{element.Name.LocalName}> names '{url}', which is not in the file.");
    }

    /// <summary>The <c>&lt;input&gt;</c> of <paramref name="element"/> with a semantic; null when it has none.</summary>
    public static XElement? Input(XElement element, string semantic) => Children(element, "input").FirstOrDefault(i => i.Attribute("semantic")?.Value == semantic);

    public static int Int(XElement element, string attribute, int fallback) =>
        int.TryParse(element.Attribute(attribute)?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : fallback;

    /// <summary>The numbers of an element's text, separated by white space. One that is not finite is zero.</summary>
    public float[] Floats(XElement? element)
    {
        var values = new List<float>();
        string text = element?.Value ?? "";
        foreach (Range token in new Tokens(text))
        {
            if (!float.TryParse(text.AsSpan()[token], NumberStyles.Float, CultureInfo.InvariantCulture, out float value))
            {
                throw Damaged($"<{element!.Name.LocalName}> holds something that is not a number.");
            }

            values.Add(float.IsFinite(value) ? value : 0f);
        }

        return [.. values];
    }

    public int[] Ints(XElement? element)
    {
        var values = new List<int>();
        string text = element?.Value ?? "";
        foreach (Range token in new Tokens(text))
        {
            if (!int.TryParse(text.AsSpan()[token], NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
            {
                throw Damaged($"<{element!.Name.LocalName}> holds something that is not a whole number.");
            }

            values.Add(value);
        }

        return [.. values];
    }

    /// <summary>The <c>&lt;source&gt;</c> that the <c>source</c> of <paramref name="input"/> names.</summary>
    public ColladaSource Source(XElement input)
    {
        XElement element = Require(input, "source");
        if (_sources.TryGetValue(element, out ColladaSource? known))
        {
            return known;
        }

        XElement accessor = Child(Child(element, "technique_common"), "accessor") ?? throw Damaged("a <source> has no <accessor>.");
        XElement array = Require(accessor, "source");
        bool names = array.Name.LocalName is "Name_array" or "IDREF_array";
        // Any number of sources may read one array.
        float[] floats = [];
        string[] strings = [];
        if (names)
        {
            if (!_names.TryGetValue(array, out string[]? words))
            {
                _names[array] = words = array.Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            }

            strings = words;
        }
        else
        {
            if (!_numbers.TryGetValue(array, out float[]? numbers))
            {
                _numbers[array] = numbers = Floats(array);
            }

            floats = numbers;
        }
        int length = names ? strings.Length : floats.Length;
        int count = Int(accessor, "count", 0);
        int stride = Int(accessor, "stride", 1);
        int offset = Int(accessor, "offset", 0);
        if (count < 0 || stride < 1 || offset < 0 || offset + ((long)count * stride) > length)
        {
            throw Damaged("an <accessor> reads past the end of its array.");
        }

        // A <param> with no name is a value that nothing reads; where none has one, all of them are read.
        XElement[] parameters = [.. Children(accessor, "param")];
        Spend(parameters.Length);
        int[] named = [.. Enumerable.Range(0, Math.Min(parameters.Length, stride)).Where(i => parameters[i].Attribute("name") is not null)];
        var source = new ColladaSource(floats, strings, offset, count, stride, named.Length > 0 ? named : [.. Enumerable.Range(0, Math.Min(stride, 4))]);
        _sources[element] = source;
        return source;
    }

    /// <summary>A matrix as COLLADA writes it (row after row, for column vectors) as one for the row vectors of <see cref="Matrix4x4"/>.</summary>
    public static Matrix4x4 Matrix(ReadOnlySpan<float> v) => new(v[0], v[4], v[8], v[12], v[1], v[5], v[9], v[13], v[2], v[6], v[10], v[14], v[3], v[7], v[11], v[15]);

    private readonly ref struct Tokens(string text)
    {
        private readonly string _text = text;

        public Enumerator GetEnumerator() => new(_text);

        public ref struct Enumerator(string text)
        {
            private readonly string _text = text;
            private int _end;

            public Range Current { get; private set; }

            public bool MoveNext()
            {
                int start = _end;
                while (start < _text.Length && char.IsWhiteSpace(_text[start]))
                {
                    start++;
                }

                int end = start;
                while (end < _text.Length && !char.IsWhiteSpace(_text[end]))
                {
                    end++;
                }

                _end = end;
                Current = start..end;
                return end > start;
            }
        }
    }
}

/// <summary>A <c>&lt;source&gt;</c>: <paramref name="Count"/> elements, <paramref name="Stride"/> values apart in an array of numbers or of names.</summary>
internal sealed record ColladaSource(float[] Floats, string[] Names, int Offset, int Count, int Stride, int[] Parameters)
{
    /// <summary>The <paramref name="component"/>th value that the element's parameters name; zero when it has fewer.</summary>
    public float Get(int index, int component) => component < Parameters.Length ? Floats[Offset + (index * Stride) + Parameters[component]] : 0f;

    /// <summary>All the values of one element: a matrix, or what an animation writes over a whole transform.</summary>
    public ReadOnlySpan<float> All(int index) => Floats.AsSpan(Offset + (index * Stride), Stride);

    public string Name(int index) => Names[Offset + (index * Stride)];
}
