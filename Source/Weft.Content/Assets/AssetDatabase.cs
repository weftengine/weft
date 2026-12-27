using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using Weft.Content.FileSystem;
using Weft.Content.Formats;
using Weft.Content.Xml;
using Weft.Core.Assets;
using Weft.Core.Logging;

namespace Weft.Content.Assets;

/// <summary>
/// Which file an asset's UID names, and which UID a file has. The UID of an imported file is in its <c>.wimp</c>, the UID of an authored one (a scene) is in its root element
/// (<see cref="AuthoredAssets"/>); the database reads them from the files, so it is always about what is on disk. To find a UID it first asks the project's list, <c>imported/assets.xml</c>
/// (written by <see cref="Import.AssetImporter"/>: one read per root), and when that has nothing (or is out of date: the file moved after the import) it scans the files of its
/// <see cref="Roots"/> once. It never writes: giving files UIDs is the importer's job, so a read-only root (a pack, a mod, a shipped game) is fine, and its assets with no UID just have none.
/// <para>
/// Results are remembered until <see cref="Refresh"/> (call it after an import, or when files change on disk). Safe to use from several threads.
/// </para>
/// </summary>
public sealed partial class AssetDatabase(VirtualFileSystem files)
{
    /// <summary>The name of the project's list of UIDs, in the <c>imported</c> folder of a root.</summary>
    public const string ListFileName = "assets.xml";

    /// <summary>The version written in the list. A list with a newer one is ignored (the scan finds the same things, only slower).</summary>
    public const int ListVersion = 1;

    private const string LogCategory = "Content";

    // Where the game's own packages and development mods live under res://: a file there is also at mod://<id>/ when that package is mounted (see PackageSet).
    private static readonly string[] s_packageFolders = ["packages/", "dev_mods/"];

    private readonly Lock _lock = new();

    // The UID of each file looked at (None for "has none"), the file a UID names, and the files that share a UID.
    private readonly Dictionary<string, AssetUid> _uidOfPath = new(StringComparer.Ordinal);
    private readonly Dictionary<AssetUid, string> _pathOfUid = [];
    private readonly Dictionary<AssetUid, string> _listed = [];
    private readonly Dictionary<string, HashSet<string>> _shippedSources = new(StringComparer.Ordinal); // per root: the sources a cooked root's index names (empty for a root that is not cooked)
    private readonly Dictionary<string, AssetUid> _shipped = new(StringComparer.Ordinal); // what a cooked list says of the files that are not in its pack (the sources of imported assets): the list is the only record of their UIDs
    private List<(AssetUid Uid, IReadOnlyList<string> Paths)> _duplicates = [];
    private bool _seeded;
    private bool _scanned;

    /// <summary>
    /// The roots of the projects whose assets can be found: <c>res://</c> first, and the host adds <c>mod://&lt;id&gt;/</c> for each mounted package in load order. When two roots have the same
    /// UID the first one wins. Change it before the database is used, or call <see cref="Refresh"/> after.
    /// </summary>
    public IList<string> Roots { get; } = ["res://"];

    /// <summary>
    /// The groups of files that have the same UID (a copied asset and its <c>.wimp</c>, or two mods that ship the same file), each with its paths and the first one the UID names.
    /// Importing a project makes a UID of its own for the copies; this is what is left when a root cannot be written to. It looks at every file of the roots once.
    /// </summary>
    public IReadOnlyList<(AssetUid Uid, IReadOnlyList<string> Paths)> Duplicates
    {
        get
        {
            lock (_lock)
            {
                Scan();
                return [.. _duplicates];
            }
        }
    }

    /// <summary>Forgets what was read, so that the next question reads the files again.</summary>
    public void Refresh()
    {
        lock (_lock)
        {
            _uidOfPath.Clear();
            _pathOfUid.Clear();
            _listed.Clear();
            _shipped.Clear();
            _shippedSources.Clear();
            _duplicates = [];
            _seeded = false;
            _scanned = false;
        }
    }

    /// <summary>The UID of the file at <paramref name="path"/>, read from its <c>.wimp</c> or, for an authored file, its root, or, for an imported artifact on the common container with no sidecar (a sub-asset), its header; <see cref="AssetUid.None"/> when the file does not exist or has none. The source of an imported asset of a cooked pack, which holds its artifact only, has the one the pack's list says.</summary>
    public AssetUid UidOf(string path)
    {
        if (string.IsNullOrEmpty(path) || !TryCanonical(AssetPart.FileOf(path), out string canonical))
        {
            return AssetUid.None;
        }

        lock (_lock)
        {
            return UidOfCanonical(canonical);
        }
    }

    /// <summary>The reference to the file at <paramref name="path"/>, or to a part of one (<see cref="AssetPart"/>): the path, normalized, and the file's UID (none when it has none).</summary>
    public AssetRef RefOf(string path) => new(!string.IsNullOrEmpty(path) && VfsPath.IsVirtual(path) ? AssetPart.Normalize(path) : path, UidOf(path));

    /// <summary>
    /// The file that <paramref name="uid"/> names, or null when no file of the roots has it. A file of a package that is mounted at <c>mod://id/</c> (and is in <see cref="Roots"/>) is
    /// given by that address, the one the rest of the engine uses for it, and not by its place under <c>res://packages/id/</c>.
    /// </summary>
    public string? PathOf(AssetUid uid)
    {
        if (uid.IsNone)
        {
            return null;
        }

        lock (_lock)
        {
            Seed();
            if (_pathOfUid.TryGetValue(uid, out string? listed) && Verified(listed, uid))
            {
                return Preferred(listed);
            }

            // Not in the list, or the list is out of date (the file was moved after the last import): the files are the truth.
            Scan();
            return _pathOfUid.TryGetValue(uid, out string? found) ? Preferred(found) : null;
        }
    }

    /// <summary>
    /// The file the reference means: its path when that file exists (the path is what people wrote, and it wins; an imported asset of a cooked pack counts as existing, since the pack holds its artifact and
    /// not the source), otherwise the file that has its UID (logged, so that whoever saves the document that
    /// holds the reference writes the new path), otherwise null. A reference to a part of a file (<see cref="AssetPart"/>) gives the path of that part in the file that was found; whether the file has it is not looked at.
    /// </summary>
    public string? Resolve(AssetRef reference)
    {
        string file = "";
        string part = "";
        bool isPart = reference.HasPath && AssetPart.TrySplit(reference.Path, out file, out part);
        if (reference.HasPath && TryCanonical(file, out string canonical) && (files.FileExists(canonical) || IsShippedSource(canonical) || (files.PathBehind(canonical) is { } behind && IsShippedSource(behind))))
        {
            return isPart ? AssetPart.Join(canonical, part) : canonical;
        }

        if (PathOf(reference.Uid) is not { } moved)
        {
            return null;
        }

        if (reference.HasPath && !(TryCanonical(file, out string wrote) && wrote == moved))
        {
            Log.Info(LogCategory, $"{reference.Path} moved to {moved}: save to update the reference.");
        }

        return isPart ? AssetPart.Join(moved, part) : moved;
    }

    /// <summary>
    /// What a script or a document names, as a path: <c>uid://…</c> becomes the file that has it, and <c>uid://…#part</c> that part of it (<see cref="AssetPart"/>); anything else is returned as it is (it is not checked here,
    /// loading it says if it is wrong).
    /// </summary>
    /// <exception cref="ContentException">The text is a <c>uid://</c> that is not valid or that no file has.</exception>
    public string ResolvePath(string pathOrUid)
    {
        if (!pathOrUid.StartsWith(AssetUid.Scheme, StringComparison.OrdinalIgnoreCase))
        {
            return pathOrUid;
        }

        int part = pathOrUid.IndexOf(AssetPart.Separator, StringComparison.Ordinal);
        if (part >= 0)
        {
            return ResolvePath(pathOrUid[..part]) + pathOrUid[part..];
        }

        if (!AssetUid.TryParse(pathOrUid, out AssetUid uid))
        {
            throw new ContentException($"'{pathOrUid}' is not a valid asset uid: expected {AssetUid.Scheme} and {AssetUid.DigitCount} characters.");
        }

        return PathOf(uid) ?? throw new ContentException($"Unknown uid {uid}: no asset has it (the file may have been deleted, or imported without its .wimp).");
    }

    // ---- The list: imported/assets.xml ----------------------------------------------------------------------------------------------

    /// <summary>
    /// What <c>imported/assets.xml</c> of <paramref name="root"/> says: each asset's path and UID. The paths are written as the folder was seen when it was imported (<c>res://models/car.glb</c>), and
    /// are put under <paramref name="root"/> here, so a package imported on its own (at <c>res://</c>) and mounted elsewhere (<c>mod://id/</c>) has the right paths. A missing, damaged or newer
    /// list is empty (what it holds can be found by scanning), and a row with no path or a bad UID is skipped.
    /// </summary>
    internal static Dictionary<string, AssetUid> Load(VirtualFileSystem files, string root = "res://")
    {
        var rows = new Dictionary<string, AssetUid>(StringComparer.Ordinal);
        string path = root + Import.AssetImporter.CacheFolder + "/" + ListFileName;
        if (!files.FileExists(path))
        {
            return rows;
        }

        try
        {
            XmlNode list = XmlFile.Read(files, path); // text, or cooked in a shipped pack
            if (list.Name != "Assets" || (int.TryParse(list.Attribute("version"), NumberStyles.None, CultureInfo.InvariantCulture, out int version) && version > ListVersion))
            {
                return rows;
            }

            foreach (XmlNode node in list.Children.Where(c => c.Name == "Asset"))
            {
                if (node.Attribute("path") is { Length: > 0 } assetPath && VfsPath.TrySplit(assetPath, out _, out string rest) && AssetUid.TryParse(node.Attribute("uid") ?? "", out AssetUid uid))
                {
                    rows[root + rest] = uid;
                }
            }
        }
        catch (ContentException)
        {
            // A damaged list (or one cooked by a newer engine) is as good as none.
        }

        return rows;
    }

    /// <summary>Writes <c>res://imported/assets.xml</c>, sorted by path so that the same assets always make the same file, and only when the text is not already what is there.</summary>
    internal static void Save(VirtualFileSystem files, IEnumerable<KeyValuePair<string, AssetUid>> rows)
    {
        var list = new XmlNode("Assets");
        list.SetAttribute("version", ListVersion.ToString(CultureInfo.InvariantCulture));
        foreach ((string path, AssetUid uid) in rows.Where(r => !r.Value.IsNone).OrderBy(r => r.Key, StringComparer.Ordinal))
        {
            var node = new XmlNode("Asset");
            node.SetAttribute("uid", uid.ToString());
            node.SetAttribute("path", path);
            list.Children.Add(node);
        }

        string target = "res://" + Import.AssetImporter.CacheFolder + "/" + ListFileName;
        string text = list.ToXml();
        if (!files.FileExists(target) || files.ReadAllText(target) != text)
        {
            files.WriteAllText(target, text);
        }
    }

    // ---- Reading the files ------------------------------------------------------------------------------------------------------------

    private void Seed()
    {
        if (_seeded)
        {
            return;
        }

        _seeded = true;
        List<string> roots = RootList();
        foreach (string root in roots)
        {
            Attempt(root + Import.AssetImporter.CacheFolder + "/" + ListFileName, () =>
            {
                // A shipped game's list is cooked (GamePacker), and its imported assets have lost their sources and sidecars: the list is believed about those.
                bool cooked = IsCooked(root);
                foreach ((string path, AssetUid uid) in Load(files, root))
                {
                    if (_listed.TryAdd(uid, path)) // the first root in the list wins
                    {
                        _pathOfUid.TryAdd(uid, path);
                    }

                    if (cooked && !files.FileExists(path))
                    {
                        _shipped.TryAdd(ModAddressOf(path, roots) ?? path, uid);
                    }
                }
            });
        }
    }

    // Does what reads the file or folder at the path for the lists of UIDs. One that cannot be read (no permission, a file that is being replaced, a folder that leads back to itself) is logged and left out: it does not take the UIDs of all the others with it.
    private static void Attempt(string path, Action read)
    {
        try
        {
            read();
        }
        catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException or ContentException)
        {
            LeftOut(path, e);
        }
    }

    private static void LeftOut(string path, Exception e) => Log.Warn(LogCategory, $"{path} is left out of the assets that are found by UID: {e.Message}");

    /// <summary>Whether <paramref name="path"/> is a source that a cooked root imported: its file is not in the pack, but its artifact is, and the index says so.</summary>
    private bool IsShippedSource(string path)
    {
        if (!Import.ImportIndex.TryRootOf(path, out string root) || !path.StartsWith(root, StringComparison.Ordinal))
        {
            return false;
        }

        lock (_lock)
        {
            if (!_shippedSources.TryGetValue(root, out HashSet<string>? sources))
            {
                sources = IsCooked(root) ? [.. Import.ImportIndex.Load(files, root).Entries.Select(e => e.Source)] : [];
                _shippedSources[root] = sources;
            }

            return sources.Contains(path[root.Length..]);
        }
    }

    private bool IsCooked(string root)
    {
        string path = root + Import.AssetImporter.CacheFolder + "/" + ListFileName;
        if (!files.FileExists(path))
        {
            return false;
        }

        using System.IO.Stream stream = files.OpenRead(path);
        Span<byte> head = stackalloc byte[4];
        return XmlBinary.IsBinary(head[..stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false)]);
    }

    /// <summary>Whether the file the list names is still there and still has that UID.</summary>
    private bool Verified(string path, AssetUid uid) => files.FileExists(path) ? UidOfCanonical(path) == uid : ShippedUid(path) == uid;

    private AssetUid ShippedUid(string path)
    {
        Seed();
        return _shipped.GetValueOrDefault(Preferred(path));
    }

    private AssetUid UidOfCanonical(string path)
    {
        if (_uidOfPath.TryGetValue(path, out AssetUid known))
        {
            return known;
        }

        // A path with no file is not remembered: a script may ask about any number of them, and a file may be made there later.
        if (!files.FileExists(path))
        {
            return ShippedUid(path);
        }

        AssetUid uid = AssetUid.None;
        if (AuthoredAssets.IsAuthored(path))
        {
            using System.IO.Stream stream = files.OpenRead(path);
            uid = AuthoredAssets.ReadUid(stream);
        }
        else if (files.FileExists(path + ImportSidecar.Suffix))
        {
            uid = ImportSidecar.ReadUid(files.ReadAllText(path + ImportSidecar.Suffix));
        }
        else if (AssetFormats.Find(path) is { Kind: AssetFormKind.Imported })
        {
            // An artifact on the common container carries its UID in its header: a sub-asset has no sidecar of its own. Only the header and the table are read (160 KiB at most); a file on disk
            // is read as far as that, but a compressed or encrypted entry of a pack can only be read whole (PackSource.OpenRead), as big as the entry is. A damaged file has no UID.
            try
            {
                using System.IO.Stream stream = files.OpenRead(path);
                uid = BinaryAsset.ReadUid(stream);
            }
            catch (System.IO.IOException)
            {
                uid = AssetUid.None;
            }
        }

        _uidOfPath[path] = uid;
        return uid;
    }

    /// <summary>Looks at every asset file of the roots, once: this is the full truth about which file has which UID, and where the duplicates are. A folder or a file that cannot be read is left out, with a line in the log.</summary>
    private void Scan()
    {
        if (_scanned)
        {
            return;
        }

        Seed();
        var groups = new Dictionary<AssetUid, List<string>>();
        List<string> roots = RootList();
        foreach ((string path, AssetUid uid) in _shipped)
        {
            Note(path, uid);
        }

        foreach (string file in EnumerateRootFiles(LeftOut))
        {
            string asset = file.EndsWith(ImportSidecar.Suffix, StringComparison.Ordinal) ? file[..^ImportSidecar.Suffix.Length] : AuthoredAssets.IsAuthored(file) ? file : "";
            if (asset.Length > 0)
            {
                Attempt(asset, () => Note(asset, UidOfCanonical(asset)));
            }
        }

        // The files an import makes besides its artifact (a model's textures) have no sidecar: their UID is in their header, and two of them with the same one are as much a duplicate as two sidecars.
        foreach (string file in EnumerateSubAssetFiles())
        {
            Attempt(file, () => Note(file, UidOfCanonical(file)));
        }

        void Note(string path, AssetUid uid)
        {
            if (uid.IsNone)
            {
                return;
            }

            if (!groups.TryGetValue(uid, out List<string>? group))
            {
                groups[uid] = group = [];
            }

            group.Add(path);
        }

        _scanned = true;
        _pathOfUid.Clear(); // the list was only a guess; what was found replaces it
        _duplicates = [];
        foreach ((AssetUid uid, List<string> paths) in groups)
        {
            // The file the project's list names keeps the UID (the others are the copies); with no list the first in load order does.
            string keeper = _listed.TryGetValue(uid, out string? listed) ? paths.Find(p => p == (ModAddressOf(listed, roots) ?? listed)) ?? paths[0] : paths[0];
            _pathOfUid[uid] = keeper;
            if (paths.Count > 1)
            {
                paths.Remove(keeper);
                paths.Insert(0, keeper);
                _duplicates.Add((uid, paths));
                Log.Warn(LogCategory, $"{uid} is on {paths.Count} files ({string.Join(", ", paths)}): {keeper} is used. Import the project to give the copies UIDs of their own.");
            }
        }
    }

    /// <summary>
    /// The files of the import cache of each root that an import made besides the artifact of an asset (<c>imported/models/car.glb/0.wtex</c>): the textures in <c>imported/</c> that no entry of the root's index names as
    /// the artifact of a source. Hidden folders (the export cache) are left out, and so are the index and the list, and so is a root that is cooked: its list is believed (it is what a pack is for, and reading every texture
    /// of a pack, which can only be read whole, to find a UID that is not there would be the cost of the game). Only the folder of a cache is looked at, nothing else of the root.
    /// </summary>
    private IEnumerable<string> EnumerateSubAssetFiles()
    {
        foreach (string root in RootList())
        {
            string cache = root + Import.AssetImporter.CacheFolder + "/";
            if (IsCooked(root) || !files.DirectoryExists(cache.TrimEnd('/')))
            {
                continue;
            }

            HashSet<string> artifacts = [];
            Attempt(cache, () => artifacts.UnionWith(Import.ImportIndex.Load(files, root).Entries.Select(e => root + e.Artifact)));
            foreach (string file in files.EnumerateFiles(cache, "*", recursive: true, skipped: LeftOut))
            {
                if (!file[cache.Length..].Split('/').Any(segment => segment.StartsWith('.')) && !artifacts.Contains(file) && AssetFormats.Texture.Matches(file))
                {
                    yield return file;
                }
            }
        }
    }

    // ---- Paths ------------------------------------------------------------------------------------------------------------------------

    /// <summary>The virtual file system the database reads (for <see cref="AssetReferences"/> and <c>Move</c>, which work on the files of the same roots).</summary>
    public VirtualFileSystem Files => files;

    /// <summary>
    /// Every file of the <see cref="Roots"/>, each once: the files of the import cache (<c>imported/</c>) and of hidden folders are left out, and so is a package's file under <c>res://packages/id/</c>
    /// when that package is a root of its own (it is listed under <c>mod://id/</c>). This is the set of files the database and the reference search both look at.
    /// </summary>
    /// <param name="skipped">Told of a folder that cannot be listed, which is then left out; null: that is an error.</param>
    internal IEnumerable<string> EnumerateRootFiles(Action<string, Exception>? skipped = null)
    {
        List<string> roots = RootList();
        foreach (string root in roots)
        {
            foreach (string file in files.EnumerateFiles(root, "*", recursive: true, skipped: skipped))
            {
                string relative = file[root.Length..];
                if (!IsCacheOrHidden(relative) && !(root == "res://" && IsMountedPackageFile(relative, roots)))
                {
                    yield return file;
                }
            }
        }
    }

    /// <summary>
    /// Every way the engine writes the path of a file: the path itself and, for a file of a package, its other address (<c>res://packages/id/x</c> is also <c>mod://id/x</c>, and the other way round;
    /// <c>mod://id/x</c> could be in either of the two package folders). Paths are canonical.
    /// </summary>
    internal static List<string> SpellingsOf(string canonical)
    {
        List<string> spellings = [canonical];
        if (canonical.StartsWith("mod://", StringComparison.Ordinal))
        {
            string inside = canonical["mod://".Length..];
            spellings.AddRange(s_packageFolders.Select(folder => "res://" + folder + inside));
            return spellings;
        }

        foreach (string folder in s_packageFolders)
        {
            string prefix = "res://" + folder;
            int slash = canonical.StartsWith(prefix, StringComparison.Ordinal) ? canonical.IndexOf('/', prefix.Length) : -1;
            if (slash > prefix.Length)
            {
                spellings.Add($"mod://{canonical[prefix.Length..slash]}/{canonical[(slash + 1)..]}");
            }
        }

        return spellings;
    }

    private List<string> RootList() => [.. Roots.Select(r => r.EndsWith('/') ? r : r + "/").Distinct(StringComparer.Ordinal)];

    private static bool TryCanonical(string path, out string canonical)
    {
        canonical = "";
        if (string.IsNullOrEmpty(path) || !VfsPath.IsVirtual(path))
        {
            return false;
        }

        canonical = VfsPath.Normalize(path);
        return true;
    }

    private static bool IsCacheOrHidden(string relative)
    {
        if (relative.StartsWith(Import.AssetImporter.CacheFolder + "/", StringComparison.Ordinal))
        {
            return true;
        }

        return relative.Split('/').Any(segment => segment.StartsWith('.'));
    }

    /// <summary>Whether the file (relative to <c>res://</c>) is in a package folder whose package is a root of its own: it is then found there, under <c>mod://</c>, and not twice.</summary>
    private static bool IsMountedPackageFile(string relative, List<string> roots) => ModAddressOf("res://" + relative, roots) is not null;

    /// <summary>The <c>mod://id/…</c> address of a file under <c>res://packages/id/</c> (or <c>dev_mods</c>), when <c>mod://id/</c> is one of the roots.</summary>
    private static string? ModAddressOf(string path, List<string> roots)
    {
        if (!path.StartsWith("res://", StringComparison.Ordinal))
        {
            return null;
        }

        string relative = path["res://".Length..];
        foreach (string folder in s_packageFolders)
        {
            if (!relative.StartsWith(folder, StringComparison.Ordinal))
            {
                continue;
            }

            string inside = relative[folder.Length..];
            int slash = inside.IndexOf('/', StringComparison.Ordinal);
            if (slash > 0 && roots.Contains($"mod://{inside[..slash]}/"))
            {
                return $"mod://{inside[..slash]}/{inside[(slash + 1)..]}";
            }
        }

        return null;
    }

    private string Preferred(string path) => ModAddressOf(path, RootList()) ?? path;
}
