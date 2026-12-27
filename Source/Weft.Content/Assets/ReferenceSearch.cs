using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Content.Packages;
using Weft.Content.Xml;
using Weft.Core.Assets;

namespace Weft.Content.Assets;

/// <summary>
/// Looking for the places that name an asset, for <see cref="AssetReferences"/>: which files to look at, how to read one without trusting it, and which attributes (or script strings) are the asset.
/// </summary>
internal static class ReferenceSearch
{
    /// <summary>The most mentions listed for one script, for all the assets looked for together. Rewrite and Move search every script, mods' too: one that spells a path millions of times must not fill the memory.</summary>
    internal const int MaxMentionsPerScript = 10_000;

    /// <summary>The length of a UID as text: <c>uid://</c> and its digits.</summary>
    private const int UidLength = 6 + AssetUid.DigitCount;

    /// <summary>
    /// A reference found in a document. <see cref="Ordinal"/> is the attribute's place among all the attributes of the document (see <see cref="ReferenceText.Attributes"/>); -1 for a script.
    /// <see cref="Raw"/> is the text of the attribute as the file says it, so that a rewrite changes the path and keeps the rest (the spelling of the UID) as it was.
    /// <see cref="Target"/> is the place in the set of assets it names (0 when one asset is looked for).
    /// </summary>
    internal readonly record struct Hit(int Ordinal, AssetReferenceSite Site, string Raw = "", int Target = 0);

    /// <summary>
    /// What looking at one file gave: its references, or why it could not be used. <see cref="Bytes"/>, <see cref="Text"/> and <see cref="Tree"/> are what the references were found in (the text and the
    /// tree are null for a cooked document, and the tree for a script), so that the same read is the one an edit is made from.
    /// </summary>
    /// <param name="Unrewritable">References that name the asset and are not rewritten: the text inside an element, and the paths in <c>game.wgam</c> and <c>mod.wmod</c>. They are reported.</param>
    internal sealed record DocumentResult(string Path, bool IsScript, string? Problem, byte[]? Bytes, string? Text, XmlNode? Tree, IReadOnlyList<Hit> Hits, IReadOnlyList<Hit>? Unrewritable = null);

    /// <summary>
    /// One asset that is looked for. <paramref name="paths"/> are all the canonical spellings of the paths that mean it. A reference is it by its path when that is one of them, and
    /// by its UID when the UID is the asset's and the reference's path does not lead to another existing file (the path wins, as in <see cref="AssetDatabase.Resolve"/>); <see cref="TargetSet"/> decides.
    /// <para>
    /// A UID that is on two files (a copy that was not imported yet) belongs, as far as the engine is concerned, to the one <see cref="AssetDatabase.PathOf"/> names. When the asset being renamed is
    /// the other one, a reference that carries that UID and a stale path is the other file's, and is not matched; only references that spell the asset's own path are.
    /// </para>
    /// </summary>
    internal sealed class Matcher
    {
        private readonly VirtualFileSystem _files;
        private readonly HashSet<string> _paths;

        public Matcher(AssetDatabase assets, AssetUid uid, IReadOnlyList<string> paths, int step = 0)
        {
            _files = assets.Files;
            Uid = uid;
            Paths = paths;
            Step = step;
            _paths = new HashSet<string>(paths, StringComparer.Ordinal);
            UidIsTheAssets = !uid.IsNone && UidBelongsToPaths(assets, uid, paths);
        }

        // The UID names the asset when no file has it, when only the UID was asked for, when the file it names is one of the asset's paths, or when the asset's own paths have no file (it has moved,
        // and the UID names it where it went). It does not when the asset exists and another file is the one the UID names: then the asset is a copy.
        private bool UidBelongsToPaths(AssetDatabase assets, AssetUid uid, IReadOnlyList<string> paths)
        {
            string? named = assets.PathOf(uid);
            return named is null || paths.Count == 0 || _paths.Contains(named) || !paths.Any(_files.FileExists);
        }

        public AssetUid Uid { get; }

        public IReadOnlyList<string> Paths { get; }

        /// <summary>Which move of a batch the asset belongs to (the files of a model's import are in the step of the model): the files that the UID rule looks at are the files after the earlier steps.</summary>
        public int Step { get; }

        /// <summary>Whether a reference with the asset's UID may be the asset (see the class).</summary>
        public bool UidIsTheAssets { get; }

        /// <summary>Nothing to look for: no UID and no path.</summary>
        public bool IsEmpty => Uid.IsNone && Paths.Count == 0;
    }

    /// <summary>
    /// Several assets looked for at once, by lookup and not by trying each one: every spelling of a path and every UID is in a dictionary, so an attribute costs one normalization and one or two lookups
    /// whatever the number of assets. A reference is the first asset (in the order given) that it is the asset of, which is what the assets looked for one after the other would give, where each later
    /// one sees the files as the earlier moves left them (<see cref="ExistsAt"/>).
    /// </summary>
    internal sealed class TargetSet
    {
        private readonly VirtualFileSystem _files;
        private readonly List<Matcher> _matchers;
        private readonly Dictionary<string, int> _byPath = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int>.AlternateLookup<ReadOnlySpan<char>> _byPathSpan;
        private readonly Dictionary<AssetUid, List<int>> _byUid = [];
        private readonly IReadOnlyDictionary<string, int>? _removedAt;
        private readonly IReadOnlyDictionary<string, int>? _createdAt;
        private readonly SearchValues<string>? _names;
        private readonly SearchValues<string>? _spellings;
        private readonly bool _namesAreUnsafe;

        /// <param name="assets">The database whose files are looked at.</param>
        /// <param name="matchers">The assets, in the order in which they win.</param>
        /// <param name="removedAt">Files that exist now and that the step of the given number moves away (an artifact, a <c>.wimp</c>): they are gone for the steps after it.</param>
        /// <param name="createdAt">Files that do not exist now and that the step of the given number makes: they are there for the steps after it.</param>
        public TargetSet(AssetDatabase assets, IReadOnlyList<Matcher> matchers, IReadOnlyDictionary<string, int>? removedAt = null, IReadOnlyDictionary<string, int>? createdAt = null)
        {
            _files = assets.Files;
            _matchers = [.. matchers];
            _removedAt = removedAt;
            _createdAt = createdAt;
            _byPathSpan = _byPath.GetAlternateLookup<ReadOnlySpan<char>>();
            var names = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < _matchers.Count; i++)
            {
                Matcher matcher = _matchers[i];
                foreach (string path in matcher.Paths)
                {
                    _ = _byPath.TryAdd(path, i);
                    _ = names.Add(VfsPath.FileName(path));
                }

                if (!matcher.Uid.IsNone)
                {
                    if (!_byUid.TryGetValue(matcher.Uid, out List<int>? list))
                    {
                        _byUid[matcher.Uid] = list = [];
                    }

                    list.Add(i);
                }
            }

            // A name with a character that a file might have written as an entity cannot be looked for as text: every document is then parsed.
            _namesAreUnsafe = names.Any(n => n.AsSpan().IndexOfAny('&', '\'') >= 0);
            _names = names.Count == 0 ? null : SearchValues.Create([.. names], StringComparison.Ordinal);
            _spellings = _byPath.Count == 0 ? null : SearchValues.Create([.. _byPath.Keys], StringComparison.Ordinal);
            SpellingLengths = [.. _byPath.Keys.Select(k => k.Length).Distinct().Order()];
        }

        public TargetSet(AssetDatabase assets, Matcher matcher)
            : this(assets, [matcher])
        {
        }

        public int Count => _matchers.Count;

        public Matcher this[int target] => _matchers[target];

        /// <summary>Nothing to look for in any of them.</summary>
        public bool IsEmpty => _matchers.TrueForAll(m => m.IsEmpty);

        /// <summary>The different lengths of the spellings, ascending: a script is looked at for a spelling of each length where one starts.</summary>
        public int[] SpellingLengths { get; }

        /// <summary>The first asset that has the canonical path as one of its spellings (a path only: a UID has no part in it), or -1.</summary>
        public int PathTarget(string canonical) => _byPath.TryGetValue(canonical, out int target) ? target : -1;

        /// <summary>Whether the text is a spelling of the path of an asset, and the asset's place.</summary>
        public bool TryPathTarget(ReadOnlySpan<char> text, out int target) => _byPathSpan.TryGetValue(text, out target);

        /// <summary>Where the first spelling of a path starts in the text, or -1.</summary>
        public int IndexOfSpelling(ReadOnlySpan<char> text) => _spellings is null ? -1 : text.IndexOfAny(_spellings);

        /// <summary>The assets that have the UID, in order; null for none.</summary>
        public IReadOnlyList<int>? TargetsOfUid(AssetUid uid) => _byUid.GetValueOrDefault(uid);

        /// <summary>Whether a file is there when the step of the given number is done: as it is now, and as the steps before it left it.</summary>
        public bool ExistsAt(string canonical, int step)
        {
            if (_createdAt is not null && _createdAt.TryGetValue(canonical, out int created) && created < step)
            {
                return true;
            }

            return _files.FileExists(canonical) && !(_removedAt is not null && _removedAt.TryGetValue(canonical, out int removed) && removed < step);
        }

        /// <summary>The place of the asset the reference is, or -1: the first one whose path is the reference's path, or whose UID is the reference's and whose path does not lead to another file.</summary>
        public int TargetOf(AssetRef value)
        {
            bool valid = value.HasPath && VfsPath.IsVirtual(value.Path);
            string canonical = valid ? VfsPath.Normalize(AssetPart.FileOf(value.Path)) : ""; // a clip of a file is a reference to the file
            int best = valid && _byPath.TryGetValue(canonical, out int byPath) ? byPath : -1;
            if (!value.Uid.IsNone && _byUid.TryGetValue(value.Uid, out List<int>? candidates))
            {
                foreach (int i in candidates)
                {
                    if (best >= 0 && i > best)
                    {
                        break;
                    }

                    if (_matchers[i].UidIsTheAssets && (!valid || !ExistsAt(canonical, _matchers[i].Step)))
                    {
                        best = i;
                        break;
                    }
                }
            }

            return best;
        }

        /// <summary>
        /// A cheap test on the text of a document before it is parsed: does it contain a UID of the assets, or the file name of one of their paths? A document that does not cannot refer to any of them. One
        /// pass for all the names and one for the UIDs, whatever their number. Not used when a name contains a character the file might have written as an entity (it would be missed).
        /// </summary>
        public bool MightMention(string text)
        {
            if (_namesAreUnsafe || (_names is not null && text.AsSpan().ContainsAny(_names)))
            {
                return true;
            }

            ReadOnlySpan<char> span = text;
            for (int at = 0; _byUid.Count > 0 && at < span.Length;)
            {
                int found = span[at..].IndexOf(AssetUid.Scheme, StringComparison.OrdinalIgnoreCase);
                if (found < 0)
                {
                    break;
                }

                at += found;
                if (at + UidLength <= span.Length && AssetUid.TryParse(span.Slice(at, UidLength), out AssetUid uid) && _byUid.ContainsKey(uid))
                {
                    return true;
                }

                at += AssetUid.Scheme.Length;
            }

            return false;
        }
    }

    // ---- Which files ------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Looks at the documents of the database's roots (and the scripts, when asked) and returns what each says about the asset, or about several assets at once (each document is read once, whatever
    /// the number of assets: <see cref="Hit.Target"/> says which one a hit is). Files with no mention of it are not returned; a file that cannot be
    /// used is, with its <see cref="DocumentResult.Problem"/>. Lazy: one file is read at a time.
    /// </summary>
    internal static IEnumerable<DocumentResult> Search(AssetDatabase assets, Matcher matcher, IReadOnlyList<string>? defFolders, bool includeScripts) =>
        Search(assets, new TargetSet(assets, matcher), defFolders, includeScripts);

    internal static IEnumerable<DocumentResult> Search(AssetDatabase assets, TargetSet set, IReadOnlyList<string>? defFolders, bool includeScripts)
    {
        if (set.IsEmpty)
        {
            yield break;
        }

        List<string> folders = [.. (defFolders ?? []).SelectMany(f => AssetDatabase.SpellingsOf(CanonicalFolder(f)))];
        foreach (string file in assets.EnumerateRootFiles())
        {
            if (IsManifest(file) && LoadManifest(assets.Files, file, set) is { } manifest)
            {
                yield return manifest;
            }

            if (IsXmlDocument(file, folders))
            {
                if (LoadXml(assets.Files, file, set) is { } document)
                {
                    yield return document;
                }
            }
            else if (file.EndsWith(ImportSidecar.Suffix, StringComparison.OrdinalIgnoreCase))
            {
                if (LoadSidecar(assets.Files, file, set) is { } sidecar)
                {
                    yield return sidecar;
                }
            }
            else if (includeScripts && RelativeNames.MayBeIn(file) && LoadScript(assets.Files, file, set) is { } script)
            {
                yield return script;
            }
        }
    }

    private static string CanonicalFolder(string folder) =>
        VfsPath.TryParse(folder, out string canonical, out string? problem) ? canonical : throw new ContentException($"'{folder}' is not a valid folder: {problem}.");

    // The game's manifest and a package's: they name files by a path relative to the game folder or to the package.
    private static bool IsManifest(string file) => file == "res://" + GameManifest.FileName || VfsPath.FileName(file) == PackageManifest.FileName;

    private static bool IsXmlDocument(string file, List<string> folders)
    {
        if (AuthoredAssets.IsAuthored(file))
        {
            return true;
        }

        return file.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)
            && folders.Exists(folder => VfsPath.IsUnder(file, folder));
    }

    // ---- Reading a file without trusting it ---------------------------------------------------------------------------------------------

    /// <summary>The bytes of the file, or the reason they cannot be used: unreadable, or larger than <see cref="AssetReferences.MaxDocumentBytes"/>.</summary>
    private static (byte[]? Bytes, string? Problem) ReadBounded(VirtualFileSystem files, string path)
    {
        try
        {
            using (Stream stream = files.OpenRead(path))
            {
                if (stream.CanSeek && stream.Length > AssetReferences.MaxDocumentBytes)
                {
                    return (null, $"larger than {AssetReferences.MaxDocumentBytes / (1024 * 1024)} MB");
                }
            }

            byte[] bytes = files.ReadAllBytes(path);
            return bytes.Length > AssetReferences.MaxDocumentBytes ? (null, $"larger than {AssetReferences.MaxDocumentBytes / (1024 * 1024)} MB") : (bytes, null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return (null, $"cannot be read: {e.Message}");
        }
    }

    // Strict: bytes that are not UTF-8 are an error and not a replacement character, because the text is written back and a replaced byte would be damage.
    private static readonly UTF8Encoding s_strictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static DocumentResult? LoadXml(VirtualFileSystem files, string path, TargetSet set)
    {
        (byte[]? bytes, string? problem) = ReadBounded(files, path);
        if (bytes is null)
        {
            return Failed(path, false, problem!);
        }

        if (XmlBinary.IsBinary(bytes))
        {
            return ParseCooked(path, bytes, set);
        }

        string text;
        try
        {
            text = s_strictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            // It cannot be edited. It is only worth a report when it could name the asset: a name in ASCII survives a lossy reading, so this finds a Latin-1 scene that has the path in it.
            return set.MightMention(Encoding.UTF8.GetString(bytes)) ? Failed(path, false, "not valid UTF-8 text") : null;
        }

        if (!set.MightMention(text))
        {
            return null;
        }

        try
        {
            XmlNode tree = XmlNode.Parse(text.TrimStart('\uFEFF'), path);
            return new DocumentResult(path, false, null, bytes, text, tree, References(path, tree, set), TextReferences(path, tree, set));
        }
        catch (XmlParseException e)
        {
            return Failed(path, false, $"not well-formed XML: {e.Reason} (line {e.Line})");
        }
        catch (ContentException e)
        {
            return Failed(path, false, e.Message);
        }
    }

    private static DocumentResult? ParseCooked(string path, byte[] bytes, TargetSet set)
    {
        try
        {
            XmlNode tree = XmlBinary.Read(bytes, path);
            List<Hit> hits = References(path, tree, set);
            List<Hit> texts = TextReferences(path, tree, set);
            return hits.Count == 0 && texts.Count == 0 ? null : new DocumentResult(path, false, null, bytes, null, tree, hits, texts);
        }
        catch (ContentException e)
        {
            return Failed(path, false, $"damaged cooked document: {e.Message}");
        }
    }

    /// <summary>
    /// The materials that the settings of a model put in its slots (<c>&lt;MaterialRemap ref&gt;</c>, see <see cref="ImportContext.ResolveReference(string)"/>) and the skeleton they name (<c>&lt;Import skeleton&gt;</c>): the only
    /// references of a <c>.wimp</c>. A path there may be written from
    /// the game folder on, without <c>res://</c>.
    /// </summary>
    private static DocumentResult? LoadSidecar(VirtualFileSystem files, string path, TargetSet set)
    {
        (byte[]? bytes, string? problem) = ReadBounded(files, path);
        if (bytes is null)
        {
            return Failed(path, false, problem!);
        }

        string text = Encoding.UTF8.GetString(bytes);
        if ((!text.Contains("MaterialRemap", StringComparison.Ordinal) && !text.Contains("skeleton", StringComparison.Ordinal)) || !set.MightMention(text))
        {
            return null;
        }

        XmlNode tree;
        try
        {
            text = s_strictUtf8.GetString(bytes);
            tree = XmlNode.Parse(text.TrimStart('\uFEFF'), path);
        }
        catch (Exception e) when (e is XmlParseException or DecoderFallbackException)
        {
            return Failed(path, false, $"cannot be read: {e.Message}");
        }

        var hits = new List<Hit>();
        List<(XmlNode Element, XmlProperty Attribute)> attributes = ReferenceText.Attributes(tree);
        for (int ordinal = 0; ordinal < attributes.Count; ordinal++)
        {
            (XmlNode element, XmlProperty attribute) = attributes[ordinal];
            bool isSkeleton = element.Name == "Import" && attribute.Name == "skeleton";
            if (!isSkeleton && (element.Name != "MaterialRemap" || attribute.Name != "ref"))
            {
                continue;
            }

            AssetRef value = AssetUid.TryParse(attribute.Value, out AssetUid uid) ? AssetRef.FromUid(uid)
                : isSkeleton && AssetRef.TryParse(attribute.Value, out AssetRef both) && !both.Uid.IsNone ? both
                : VfsPath.TryParse(VfsPath.Combine("res://", attribute.Value), out string full, out _) ? AssetRef.FromPath(full) : default;
            if (!value.IsEmpty && set.TargetOf(value) is var target and >= 0)
            {
                hits.Add(new Hit(ordinal, new AssetReferenceSite(path, element.Line, element.Name, attribute.Name, value), attribute.Value, target));
            }
        }

        return hits.Count == 0 ? null : new DocumentResult(path, false, null, bytes, text, tree, hits);
    }

    private static DocumentResult Failed(string path, bool isScript, string problem) => new(path, isScript, problem, null, null, null, []);

    // ---- XML attributes ---------------------------------------------------------------------------------------------------------------

    // Each asset may be named MaxReferencesPerDocument times in a document, as when it is moved alone; the total is bounded as well (a plan keeps a record of each reference).
    private static int TotalCap(TargetSet set) => AssetReferences.MaxReferencesPerDocument * Math.Min(set.Count, 10);

    internal static List<Hit> References(string path, XmlNode tree, TargetSet set)
    {
        var hits = new List<Hit>();
        var counts = new int[set.Count];
        int total = TotalCap(set);
        List<(XmlNode Element, XmlProperty Attribute)> attributes = ReferenceText.Attributes(tree);
        for (int ordinal = 0; ordinal < attributes.Count; ordinal++)
        {
            (XmlNode element, XmlProperty attribute) = attributes[ordinal];
            if (AssetRef.TryParse(attribute.Value, out AssetRef value) && !value.IsEmpty && set.TargetOf(value) is var target and >= 0)
            {
                if (++counts[target] > AssetReferences.MaxReferencesPerDocument || hits.Count >= total)
                {
                    throw new ContentException(set.Count == 1
                        ? $"it names the asset more than {AssetReferences.MaxReferencesPerDocument} times"
                        : $"it names one of the assets more than {AssetReferences.MaxReferencesPerDocument} times (or all of them more than {total} times)");
                }

                hits.Add(new Hit(ordinal, new AssetReferenceSite(path, element.Line, element.Name, attribute.Name, value), attribute.Value, target));
            }
        }

        return hits;
    }

    // ---- What is not rewritten ------------------------------------------------------------------------------------------------------

    // Text inside an element (<Model>res://models/car.glb</Model>): the rewrite edits attributes only, so these are found and reported.
    private static List<Hit> TextReferences(string path, XmlNode tree, TargetSet set)
    {
        var sites = new List<Hit>();
        CollectText(path, tree, set, sites);
        return sites;
    }

    private static void CollectText(string path, XmlNode element, TargetSet set, List<Hit> sites)
    {
        if (element.Text.Length > 0 && sites.Count < TotalCap(set) && AssetRef.TryParse(element.Text, out AssetRef value) && !value.IsEmpty && set.TargetOf(value) is var target and >= 0)
        {
            sites.Add(new Hit(-1, new AssetReferenceSite(path, element.Line, element.Name, "", value), "", target));
        }

        foreach (XmlNode child in element.Children)
        {
            CollectText(path, child, set, sites);
        }
    }

    /// <summary>
    /// The paths in <c>game.wgam</c> (<c>&lt;EntryScene path&gt;</c>, <c>&lt;Icon path&gt;</c>: relative to the game folder) and <c>mod.wmod</c> (<c>&lt;Script path&gt;</c>: relative to the package) that are
    /// the asset. They are not rewritten: a manifest is written by hand and read by the exporter, and a path there is not an <see cref="AssetRef"/>. Each site's value is the full path it names.
    /// </summary>
    private static DocumentResult? LoadManifest(VirtualFileSystem files, string file, TargetSet set)
    {
        (byte[]? bytes, _) = ReadBounded(files, file);
        if (bytes is null || XmlBinary.IsBinary(bytes))
        {
            return null;
        }

        XmlNode tree;
        try
        {
            tree = XmlNode.Parse(s_strictUtf8.GetString(bytes).TrimStart('\uFEFF'), file);
        }
        catch (Exception e) when (e is XmlParseException or DecoderFallbackException)
        {
            return null; // a manifest that cannot be read is reported by whatever loads it
        }

        bool game = file == "res://" + GameManifest.FileName;
        string folder = VfsPath.DirectoryOf(file);
        var sites = new List<Hit>();
        foreach (XmlNode element in tree.Children)
        {
            string? written = element.Attribute("path");
            bool names = game ? element.Name is "EntryScene" or "Icon" : element.Name == "Script";
            if (written is null || !names || !VfsPath.TryParse(VfsPath.Combine(folder, written), out string full, out _))
            {
                continue;
            }

            if (set.PathTarget(full) is var target and >= 0)
            {
                sites.Add(new Hit(-1, new AssetReferenceSite(file, element.Line, element.Name, "path", new AssetRef(full, AssetUid.None)), "", target));
            }
        }

        return sites.Count == 0 ? null : new DocumentResult(file, false, null, null, null, null, [], sites);
    }

    // ---- Scripts ----------------------------------------------------------------------------------------------------------------------

    private static DocumentResult? LoadScript(VirtualFileSystem files, string path, TargetSet set)
    {
        (byte[]? bytes, string? problem) = ReadBounded(files, path);
        if (bytes is null)
        {
            return Failed(path, true, problem!);
        }

        string text = Encoding.UTF8.GetString(bytes); // only read, never written back: a replacement character is harmless here
        List<Hit> hits = Mentions(path, text, set);
        hits.AddRange(RelativeMentions(path, text, set));
        return hits.Count == 0 ? null : new DocumentResult(path, true, null, bytes, text, null, hits);
    }

    /// <summary>
    /// Every place the text spells an asset's path (any of its spellings) or its UID, in text order, at most <see cref="MaxMentionsPerScript"/> of them in all (the first ones: a script that spells a
    /// path a million times is not read as a million rows, and neither is a batch of a thousand files that all appear in it). A path counts only when it is not part of a longer name (<c>a.glb</c> is not in
    /// <c>a.glb.bak</c> or <c>a.glbx</c>); a UID that follows a path as <c>path|uid://…</c> is part of that mention and not another one. One pass over the text for the paths, one for the UIDs, and one for the line numbers:
    /// the time is linear in its length, whatever the number of assets.
    /// </summary>
    private static List<Hit> Mentions(string path, string text, TargetSet set)
    {
        var found = new List<(int Index, int Length, AssetRef Value, int Target)>();
        var uidOfPathMention = new HashSet<(int At, int Target)>(); // where the UID of each "path|uid://…" starts: it is not found again
        ReadOnlySpan<char> span = text;
        int[] lengths = set.SpellingLengths;
        for (int from = 0; found.Count < MaxMentionsPerScript && from < span.Length;)
        {
            int next = set.IndexOfSpelling(span[from..]);
            if (next < 0)
            {
                break;
            }

            int at = from + next;
            foreach (int length in lengths)
            {
                int end = at + length;
                if (end > span.Length)
                {
                    break;
                }

                if (set.TryPathTarget(span.Slice(at, length), out int target) && IsWholeName(text, at, end))
                {
                    AssetUid uid = set[target].Uid;
                    int uidLength = LengthOfUidAfter(text, end, uid);
                    found.Add((at, length + uidLength, new AssetRef(text.Substring(at, length), uidLength > 0 ? uid : AssetUid.None), target));
                    if (uidLength > 0)
                    {
                        _ = uidOfPathMention.Add((end + uidLength - uid.ToString().Length, target));
                    }
                }
            }

            from = at + 1;
        }

        AddUidMentions(text, set, uidOfPathMention, found);
        found.Sort((a, b) => a.Index != b.Index ? a.Index.CompareTo(b.Index) : a.Target.CompareTo(b.Target));
        if (found.Count > MaxMentionsPerScript)
        {
            found.RemoveRange(MaxMentionsPerScript, found.Count - MaxMentionsPerScript);
        }

        // The line numbers in one pass: count the line ends between one mention and the next.
        var hits = new List<Hit>(found.Count);
        int line = 1;
        int position = 0;
        foreach ((int index, _, AssetRef value, int target) in found)
        {
            line += span[position..index].Count('\n');
            position = index;
            hits.Add(new Hit(-1, new AssetReferenceSite(path, line, "", "", value), "", target));
        }

        return hits;
    }

    // The assets that a script or a UI document names from where it is: require("./x"), src="icon.png". Raw is the name as it is written.
    private static List<Hit> RelativeMentions(string path, string text, TargetSet set)
    {
        var hits = new List<Hit>();
        int line = 1;
        int position = 0;
        foreach ((int index, string name) in RelativeNames.In(path, text))
        {
            foreach (string named in RelativeNames.PathsOf(path, name))
            {
                if (set.PathTarget(named) is var target and >= 0)
                {
                    line += text.AsSpan(position, index - position).Count('\n');
                    position = index;
                    hits.Add(new Hit(-1, new AssetReferenceSite(path, line, "", "", AssetRef.FromPath(named)), name, target));
                    break;
                }
            }

            if (hits.Count >= MaxMentionsPerScript)
            {
                break;
            }
        }

        return hits;
    }

    /// <summary>
    /// What the script or UI document at <paramref name="from"/> names from where it is and would not find from <paramref name="to"/>: files that stay where they are (the ones that move as well are found in the
    /// search of all documents). Nothing when it stays in its folder, or is another kind of file.
    /// </summary>
    internal static IEnumerable<AssetReferenceSite> NamesLostByMoving(VirtualFileSystem files, TargetSet set, string from, string to)
    {
        if (!RelativeNames.MayBeIn(from) || VfsPath.DirectoryOf(from) == VfsPath.DirectoryOf(to) || !files.FileExists(from) || ReadBounded(files, from).Bytes is not { } bytes)
        {
            yield break;
        }

        string text = Encoding.UTF8.GetString(bytes);
        int count = 0;
        int line = 1;
        int position = 0;
        foreach ((int index, string name) in RelativeNames.In(from, text))
        {
            if (RelativeNames.PathsOf(from, name).FirstOrDefault(files.FileExists) is not { } named || set.PathTarget(named) >= 0 || RelativeNames.Means(to, name, named))
            {
                continue;
            }

            if (++count > MaxMentionsPerScript)
            {
                yield break;
            }

            line += text.AsSpan(position, index - position).Count('\n');
            position = index;
            yield return new AssetReferenceSite(from, line, "", "", AssetRef.FromPath(named));
        }
    }

    // The length of a "|uid://…" right after the path (0 when there is none) when it is the asset's UID; the name of a part of the file ("#Walk") may be between them, and is counted.
    private static int LengthOfUidAfter(string text, int end, AssetUid uid)
    {
        if (uid.IsNone || end >= text.Length)
        {
            return 0;
        }

        string uidText = uid.ToString();
        if (text[end] == AssetPart.Separator)
        {
            ReadOnlySpan<char> rest = text.AsSpan(end);
            int stop = rest.IndexOfAny("\"'`\r\n");
            int at = (stop < 0 ? rest : rest[..stop]).IndexOf(AssetRef.Separator + uidText, StringComparison.OrdinalIgnoreCase);
            return at < 0 ? 0 : at + 1 + uidText.Length;
        }

        if (text[end] != AssetRef.Separator)
        {
            return 0;
        }

        return string.Compare(text, end + 1, uidText, 0, uidText.Length, StringComparison.OrdinalIgnoreCase) == 0 ? 1 + uidText.Length : 0;
    }

    private static void AddUidMentions(string text, TargetSet set, HashSet<(int At, int Target)> uidOfPathMention, List<(int Index, int Length, AssetRef Value, int Target)> found)
    {
        ReadOnlySpan<char> span = text;
        int count = 0;
        for (int from = 0; count < MaxMentionsPerScript && from < span.Length;)
        {
            int next = span[from..].IndexOf(AssetUid.Scheme, StringComparison.OrdinalIgnoreCase);
            if (next < 0)
            {
                break;
            }

            int at = from + next;
            from = at + 1;
            int end = at + UidLength;
            if (end > span.Length || !AssetUid.TryParse(span.Slice(at, UidLength), out AssetUid uid) || set.TargetsOfUid(uid) is not { } targets)
            {
                continue;
            }

            bool partOfLonger = end < text.Length && char.IsAsciiLetterOrDigit(text[end]);
            if (partOfLonger)
            {
                continue;
            }

            foreach (int target in targets)
            {
                if (!uidOfPathMention.Contains((at, target)))
                {
                    found.Add((at, UidLength, AssetRef.FromUid(uid), target));
                    count++;
                }
            }
        }
    }

    // The characters before and after must not make the match a piece of a longer path: "xres://a.glb", "res://a.glb.bak", "res://a.glbx", "res://a.glb/child".
    private static bool IsWholeName(string text, int start, int end)
    {
        if (start > 0 && (char.IsAsciiLetterOrDigit(text[start - 1]) || text[start - 1] == '_'))
        {
            return false;
        }

        if (end >= text.Length)
        {
            return true;
        }

        char next = text[end];
        if (char.IsAsciiLetterOrDigit(next) || next is '_' or '-' or '/')
        {
            return false;
        }

        // A dot ends a sentence ("see res://a.glb.") unless a name goes on after it ("res://a.glb.bak").
        return next != '.' || end + 1 >= text.Length || !char.IsAsciiLetterOrDigit(text[end + 1]);
    }
}
