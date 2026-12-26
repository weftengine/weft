using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Weft.Content.FileSystem;

namespace Weft.Content.Xml;

/// <summary>A folder of definitions: where it is in the file system, and the package it belongs to (the first thing that loads is the game's own).</summary>
public sealed record DefFolder(string Package, string Path);

/// <summary>What a file did to a definition.</summary>
public enum DefRole
{
    /// <summary>It defined it (the first file to do so).</summary>
    Definition,

    /// <summary>It defined it again: the definition now is this file's, and the earlier one is gone.</summary>
    Replacement,

    /// <summary>It changed it (<c>patch="true"</c>).</summary>
    Patch,
}

/// <summary>A file that made a definition: <see cref="Line"/> is where the definition starts in it.</summary>
public sealed record DefSource(string Package, string Path, int Line, DefRole Role);

/// <summary>One definition: an element with an <c>id</c>, as it is after every file that touched it, and what it decodes to.</summary>
public sealed class Def
{
    internal Def(string type, string id, XmlNode node, DefSource source)
    {
        Type = type;
        Id = id;
        Node = node;
        Sources = [source];
        Value = new DefRecord();
    }

    /// <summary>The element's name: <c>Crate</c> in <c>&lt;Crate id="wooden"/&gt;</c>.</summary>
    public string Type { get; }

    public string Id { get; }

    /// <summary>The definition's XML with its patches merged in.</summary>
    public XmlNode Node { get; internal set; }

    /// <summary>Decoded against the schemas (<see cref="SchemaSet.Decode"/>), or generically when there is no schema for the type.</summary>
    public DefValue Value { get; internal set; }

    /// <summary>True when a schema described the type.</summary>
    public bool Declared { get; internal set; }

    /// <summary>The files that made the definition, in the order they were loaded: the one that defined it, then its patches. A mod patching a definition can find the files beside the original from here.</summary>
    public List<DefSource> Sources { get; }

    /// <summary>The file that defines it now.</summary>
    public DefSource Defined => Sources.Find(s => s.Role != DefRole.Patch)!;
}

/// <summary>
/// The definitions of a game and its mods: every <c>.xml</c> file of the content folders, read in load order (a folder's files sorted, then its folders, each the same way), each
/// file holding one definition (a root element with an <c>id</c>) or a list of them (the root's children). A definition is identified by its type (the element's name) and its id.
/// A later file <em>replaces</em> a definition with the same id (with a warning that names both files), <em>patches</em> it with <c>patch="true"</c> (see <see cref="Merge"/>), or
/// <em>removes</em> it with <c>remove="true"</c>. Each definition is then checked against the schemas and decoded; what is wrong is in <see cref="Problems"/>, and the definition is
/// still there, with whatever could be made of it.
/// </summary>
public sealed class DefDatabase
{
    private readonly List<Def> _defs = [];
    private readonly Dictionary<(string Type, string Id), Def> _byKey = [];
    private readonly List<SchemaProblem> _problems = [];

    private DefDatabase()
    {
    }

    /// <summary>Every definition, in the order they were first defined.</summary>
    public IReadOnlyList<Def> All => _defs;

    /// <summary>The types that have definitions, sorted.</summary>
    public IReadOnlyList<string> Types => [.. _defs.Select(d => d.Type).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    public IReadOnlyList<SchemaProblem> Problems => _problems;

    /// <summary>The schemas the definitions were checked against, or null when there were none: what typed data assets (<c>.wdat</c>) are checked against too, so that they follow a reload of the definitions.</summary>
    public SchemaSet? Schemas { get; private set; }

    public bool HasErrors => _problems.Any(p => p.Severity == ProblemSeverity.Error);

    public IReadOnlyList<Def> OfType(string type) => [.. _defs.Where(d => d.Type == type)];

    public Def? Get(string type, string id) => _byKey.GetValueOrDefault((type, id));

    /// <summary>Reads the definitions in <paramref name="folders"/> (in this order) from <paramref name="files"/> and checks them against <paramref name="schemas"/> (none: they are read as plain XML).</summary>
    public static DefDatabase Load(VirtualFileSystem files, IReadOnlyList<DefFolder> folders, SchemaSet? schemas = null)
    {
        var database = new DefDatabase();
        foreach (DefFolder folder in folders)
        {
            try
            {
                foreach (string path in FilesInOrder(files, folder.Path))
                {
                    database.ReadFile(files, folder, path);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                database._problems.Add(new SchemaProblem(ProblemSeverity.Error, "", folder.Path, 0, "the folder cannot be read: " + e.Message));
            }
        }

        database.Schemas = schemas;
        database.Decode(schemas);
        return database;
    }

    /// <summary>The files of a folder sorted, then its folders, each the same way.</summary>
    private static List<string> FilesInOrder(VirtualFileSystem files, string folder)
    {
        List<string> found = files.EnumerateFiles(folder, "*.xml", recursive: true);
        found.Sort(FilesBeforeFolders);
        return found;
    }

    private static int FilesBeforeFolders(string a, string b)
    {
        int start = a.AsSpan().CommonPrefixLength(b);
        start = start == 0 ? 0 : a.LastIndexOf('/', start - 1) + 1; // the first segment that differs
        int endA = a.IndexOf('/', start), endB = b.IndexOf('/', start);
        if (endA < 0 != endB < 0)
        {
            return endA < 0 ? -1 : 1;
        }

        return a.AsSpan(start..(endA < 0 ? a.Length : endA)).SequenceCompareTo(b.AsSpan(start..(endB < 0 ? b.Length : endB)));
    }

    private void ReadFile(VirtualFileSystem files, DefFolder folder, string path)
    {
        XmlNode root;
        try
        {
            root = XmlFile.Read(files, path); // text, or cooked in a shipped pack
        }
        catch (XmlParseException e)
        {
            _problems.Add(new SchemaProblem(ProblemSeverity.Error, "", path, e.Line, "the file is not well-formed XML: " + e.Reason));
            return;
        }
        catch (ContentException e)
        {
            _problems.Add(new SchemaProblem(ProblemSeverity.Error, "", path, 0, "the cooked file cannot be read: " + e.Message));
            return;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _problems.Add(new SchemaProblem(ProblemSeverity.Error, "", path, 0, "the file cannot be read: " + e.Message));
            return;
        }

        IEnumerable<XmlNode> nodes = root.HasAttribute("id") ? [root] : root.Children;
        foreach (XmlNode node in nodes)
        {
            if (node.Attribute("id") is not { Length: > 0 } id)
            {
                _problems.Add(new SchemaProblem(ProblemSeverity.Error, node.Name, path, node.Line, $"a definition (<{node.Name}>) needs an id."));
                continue;
            }

            Apply(node, id, folder.Package, path);
        }
    }

    private void Apply(XmlNode node, string id, string package, string path)
    {
        (string, string) key = (node.Name, id);
        string label = $"{node.Name} '{id}'";
        _byKey.TryGetValue(key, out Def? existing);
        if (node.Attribute("remove") == "true")
        {
            if (existing is null)
            {
                Warn(node, path, $"removes {label}, which does not exist.");
                return;
            }

            _defs.Remove(existing);
            _byKey.Remove(key);
            return;
        }

        if (node.Attribute("patch") == "true")
        {
            if (existing is null)
            {
                Warn(node, path, $"patches {label}, which does not exist.");
                return;
            }

            existing.Node = Merge(existing.Node, node);
            existing.Sources.Add(new DefSource(package, path, node.Line, DefRole.Patch));
            return;
        }

        var def = new Def(node.Name, id, node, new DefSource(package, path, node.Line, existing is null ? DefRole.Definition : DefRole.Replacement));
        if (existing is not null)
        {
            DefSource before = existing.Defined;
            Warn(node, path, $"replaces {label} defined in {before.Path} (package '{before.Package}').");
            _defs[_defs.IndexOf(existing)] = def;
        }
        else
        {
            _defs.Add(def);
        }

        _byKey[key] = def;
    }

    private void Warn(XmlNode node, string path, string message) => _problems.Add(new SchemaProblem(ProblemSeverity.Warning, node.Name, path, node.Line, message));

    private void Decode(SchemaSet? schemas)
    {
        var undescribed = new HashSet<string>(StringComparer.Ordinal);
        foreach (Def def in _defs)
        {
            if (schemas is null)
            {
                def.Value = Generic(def.Node);
                continue;
            }

            DecodeResult result = schemas.Decode(def.Node, def.Defined.Path);
            def.Value = result.Value;
            def.Declared = result.Declared;
            _problems.AddRange(result.Problems.Select(p => p with { Path = $"{p.Path} ({def.Id})" }));
            if (!result.Declared && undescribed.Add(def.Type))
            {
                _problems.Add(new SchemaProblem(ProblemSeverity.Warning, def.Type, def.Defined.Path, def.Defined.Line, $"no schema describes <{def.Type}>; its definitions are read as plain XML."));
            }
        }
    }

    private static DefValue Generic(XmlNode node) => new SchemaSet().Decode(node).Value;

    // ---- Patching -------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// <paramref name="patch"/> merged into <paramref name="original"/> (neither changes): an attribute of the patch replaces the original's (and adds it when it has none), its text
    /// replaces the text, and its children are matched with the original's children by name and <c>id</c> or, without an <c>id</c>, by name and place (the second <c>&lt;Unit/&gt;</c>
    /// of a patch is the second of the original). A matched child is merged the same way, one with <c>remove="true"</c> removes its match, and one that matches nothing is added at the end.
    /// A child with <c>append="true"</c> is never matched: it is always added at the end (how to add a third <c>&lt;Tag&gt;</c> to a definition that has two). The <c>patch</c>, <c>remove</c> and
    /// <c>append</c> attributes are not kept.
    /// </summary>
    public static XmlNode Merge(XmlNode original, XmlNode patch)
    {
        XmlNode result = original.Clone();
        MergeInto(result, patch);
        return result;
    }

    // The patch merged into an element that is nobody else's. Linear in the size of the two: definitions and prefabs come from mods, and may be as large as a document may be.
    private static void MergeInto(XmlNode target, XmlNode patch)
    {
        MergeAttributes(target, patch);
        if (patch.Text.Length > 0)
        {
            target.Text = patch.Text;
        }

        if (patch.Children.Count == 0)
        {
            return;
        }

        var places = new Places(target.Children);
        var removed = new HashSet<int>();
        var added = new List<XmlNode>();
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (XmlNode child in patch.Children)
        {
            int place = seen.GetValueOrDefault(child.Name);
            seen[child.Name] = place + 1;

            bool append = child.Attribute("append") == "true";
            int match = append ? -1 : places.Find(child, place);
            if (removed.Contains(match))
            {
                match = -1;
            }

            bool remove = child.Attribute("remove") == "true";
            if (match < 0)
            {
                if (!remove)
                {
                    var made = new XmlNode(child.Name, child.Line) { Origin = child.Origin };
                    MergeInto(made, child);
                    added.Add(made);
                }
            }
            else if (remove)
            {
                removed.Add(match);
            }
            else
            {
                MergeInto(target.Children[match], child);
            }
        }

        if (removed.Count > 0)
        {
            XmlNode[] kept = [.. target.Children.Where((_, i) => !removed.Contains(i))];
            target.Children.Clear();
            target.Children.AddRange(kept);
        }

        target.Children.AddRange(added);
    }

    private static void MergeAttributes(XmlNode target, XmlNode patch)
    {
        // Where each attribute is; a few are quicker to look through.
        Dictionary<string, int>? places = null;
        if (target.Attributes.Count + patch.Attributes.Count > 32)
        {
            places = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < target.Attributes.Count; i++)
            {
                places.TryAdd(target.Attributes[i].Name, i);
            }
        }

        foreach (XmlProperty attribute in patch.Attributes)
        {
            if (attribute.Name is "patch" or "remove" or "append")
            {
                continue;
            }

            if (places is null)
            {
                target.SetAttribute(attribute.Name, attribute.Value);
            }
            else if (places.TryGetValue(attribute.Name, out int at))
            {
                target.Attributes[at] = attribute;
            }
            else
            {
                places[attribute.Name] = target.Attributes.Count;
                target.Attributes.Add(attribute);
            }
        }
    }

    /// <summary>The children an element had before a patch, by name and id and by name and place (those the patch removes keep their places, so that its numbering means what its author counted).</summary>
    private sealed class Places
    {
        private readonly Dictionary<(string Name, string Id), int> _byId = [];
        private readonly Dictionary<string, List<int>> _byName = new(StringComparer.Ordinal);

        public Places(List<XmlNode> children)
        {
            for (int i = 0; i < children.Count; i++)
            {
                XmlNode child = children[i];
                if (child.Attribute("id") is { } id)
                {
                    _byId.TryAdd((child.Name, id), i);
                }

                if (!_byName.TryGetValue(child.Name, out List<int>? places))
                {
                    _byName[child.Name] = places = [];
                }

                places.Add(i);
            }
        }

        /// <summary>The index of the child that <paramref name="patch"/> is for: the one with its name and id or, without an id, the <paramref name="place"/>th of its name; -1 when there is none.</summary>
        public int Find(XmlNode patch, int place)
        {
            if (patch.Attribute("id") is { } id)
            {
                return _byId.GetValueOrDefault((patch.Name, id), -1);
            }

            return _byName.TryGetValue(patch.Name, out List<int>? places) && place < places.Count ? places[place] : -1;
        }
    }
}
