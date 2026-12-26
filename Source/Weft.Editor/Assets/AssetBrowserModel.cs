using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Weft.Content;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Core.Logging;
using Weft.Host;

namespace Weft.Editor.Assets;

/// <summary>
/// What the asset browser shows and does, without a window: the folder it is in, the rows of that folder (folders first, then files; sorted, filtered), the selection, where each asset's import stands, and the
/// operations on files (create a folder or a document from a template, delete with the list of what refers to it: <see cref="AssetBrowserModel.PlanDelete"/>). The panel draws it and forwards clicks; tests drive it
/// with a project and no ImGui.
/// <para>
/// <b>What is listed.</b> The files and folders of the virtual file system under the current folder, as the game sees them (<c>res://</c> and each package's <c>mod://id</c>). Left out: names that start with a dot,
/// <c>.wimp</c> sidecars (they follow their asset), and the import cache, the <c>imported/</c> folder of a root or of a package (the importer owns it: nothing in it is offered, renamed or deleted from here). What an import
/// made from an asset and keeps beside its artifact (a model's textures) is shown as read-only <i>sub-asset</i> rows under the asset, when it is expanded. Which file is which kind comes from the table of formats
/// (<see cref="AssetFormats"/>) and nowhere else.
/// </para>
/// <para>
/// <b>When it looks again.</b> The rows are rebuilt when the project says files changed (<see cref="EditorProject.AssetsVersion"/>: the hot reloader saw changes, an import ended, an operation here wrote), when the
/// session is replaced (Play, Stop), when the folder, the filter or the sort changes, and at most once in <see cref="RefreshSeconds"/> for changes the reloader does not report. An asset's import status is looked at
/// only when the files changed, and a few at a time (<see cref="ComputeStatuses"/>), because it hashes the file.
/// </para>
/// <para>Everything is called from the main thread.</para>
/// </summary>
/// <param name="project">The open project. Its session's file system is read at each use, so Play and Stop do not leave the model with a disposed one.</param>
public sealed partial class AssetBrowserModel(EditorProject project)
{
    /// <summary>The longest the list of a folder is kept when nothing says files changed, in seconds.</summary>
    public const double RefreshSeconds = 1.0;

    /// <summary>The smallest and the largest size of a tile in the grid, in points.</summary>
    public const float MinTile = 48f, MaxTile = 160f;

    private static readonly string[] s_packageFolders = ["packages", "dev_mods"];

    private readonly EditorProject _project = project ?? throw new ArgumentNullException(nameof(project));
    private readonly HashSet<string> _expanded = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AssetStatus> _statuses = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _subfolders = new(StringComparer.Ordinal);
    private Dictionary<string, IReadOnlyList<ImportedSubAsset>> _subAssets = new(StringComparer.Ordinal);
    private Dictionary<string, string> _ownerOf = new(StringComparer.Ordinal);
    private string _folder = "res://";
    private string _filter = "";
    private BrowserSort _sort = BrowserSort.Name;
    private bool _descending;
    private float _tile = 96f;
    private List<BrowserEntry> _entries = [];
    private int _seenVersion = -1;
    private object? _seenSession;
    private bool _dirty = true;
    private double _builtAt = double.NegativeInfinity;
    private double _now;
    private string? _reveal;
    private AssetImporter? _importer;
    private object? _importerSession;

    // ---- Where it is ---------------------------------------------------------------------------------------------------------------

    /// <summary>The project the browser shows the files of.</summary>
    public EditorProject Project => _project;

    /// <summary>The folder shown, as a virtual path without a slash at the end (<c>res://models</c>), or a scheme's root (<c>res://</c>). It is always a folder that exists: one that went away is replaced by the nearest one above it.</summary>
    public string Folder
    {
        get
        {
            Refresh();
            return _folder;
        }
    }

    /// <summary>Raised when the selection changed.</summary>
    public event Action? SelectionChanged;

    /// <summary>Counts changes of what is shown or selected: a panel that keeps something derived compares it to see whether to rebuild.</summary>
    public int Version { get; private set; }

    /// <summary>The roots one can start from: <c>res://</c>, then each mounted package (<c>mod://id</c>), in load order.</summary>
    public IReadOnlyList<string> Roots
    {
        get
        {
            List<string> roots = ["res://"];
            if (Assets is { } assets)
            {
                foreach (string root in assets.Roots)
                {
                    string canonical = root.TrimEnd('/');
                    if (canonical.StartsWith("mod://", StringComparison.Ordinal) && canonical.Length > "mod://".Length && !roots.Contains(canonical))
                    {
                        roots.Add(canonical);
                    }
                }
            }

            return roots;
        }
    }

    /// <summary>The links of the path of <see cref="Folder"/>, from its root: <c>res://</c>, <c>models</c>, <c>props</c>.</summary>
    public IReadOnlyList<Breadcrumb> Breadcrumbs
    {
        get
        {
            string folder = Folder;
            var list = new List<Breadcrumb>();
            string? current = folder;
            while (current is not null)
            {
                list.Add(new Breadcrumb(IsRoot(current) ? current : VfsPath.FileName(current), current));
                current = IsRoot(current) ? null : VfsPath.ParentOf(current);
            }

            list.Reverse();
            return list;
        }
    }

    /// <summary>What a person reads for a root or a folder: <c>Game</c> for <c>res://</c>, the package's id for <c>mod://id</c>, a folder's own name.</summary>
    public static string DisplayName(string folder) => folder == "res://" ? "Game" : IsRoot(folder) && folder.StartsWith("mod://", StringComparison.Ordinal) ? folder["mod://".Length..].TrimEnd('/') : VfsPath.FileName(folder);

    /// <summary>Shows the folder <paramref name="folder"/> (a virtual path). The filter and the selection are cleared, and the folder shown before is kept for <see cref="GoBack"/>. False, and nothing changes, when it is not a folder of the game or is not one the browser lists (the import cache, a hidden folder).</summary>
    public bool Navigate(string folder) => Go(folder, remember: true);

    private bool Go(string folder, bool remember)
    {
        ArgumentNullException.ThrowIfNull(folder);
        if (Files is not { } files || !VfsPath.TryParse(folder, out string canonical, out _) || !VfsPath.IsVirtual(canonical))
        {
            return false;
        }

        canonical = Canonical(canonical);
        if ((canonical != "res://" && !files.DirectoryExists(canonical)) || IsInCache(canonical))
        {
            return false;
        }

        if (canonical != _folder)
        {
            if (remember)
            {
                _back.Add(_folder);
                if (_back.Count > MaxHistory)
                {
                    _back.RemoveAt(0);
                }

                _forward.Clear();
            }

            _folder = canonical;
            _filter = "";
            _selected.Clear();
            _active = _anchor = null;
            Touch();
            SelectionChanged?.Invoke();
        }

        return true;
    }

    /// <summary>How many folders <see cref="GoBack"/> can step through.</summary>
    public const int MaxHistory = 64;

    private readonly List<string> _back = [];
    private readonly List<string> _forward = [];

    /// <summary>Whether there is a folder shown before this one to go back to (<see cref="GoBack"/>).</summary>
    public bool CanGoBack => _back.Count > 0;

    /// <summary>Whether <see cref="GoBack"/> was used and there is a folder to come forward to (<see cref="GoForward"/>).</summary>
    public bool CanGoForward => _forward.Count > 0;

    /// <summary>Shows the folder that was shown before this one, the way a back button does; a folder that is gone since is skipped. False when there is none. <see cref="GoForward"/> returns.</summary>
    public bool GoBack() => Step(_back, _forward);

    /// <summary>Shows the folder <see cref="GoBack"/> left; false when there is none. Navigating somewhere else drops what could be come forward to.</summary>
    public bool GoForward() => Step(_forward, _back);

    private bool Step(List<string> from, List<string> to)
    {
        string current = Folder;
        while (from.Count > 0)
        {
            string target = from[^1];
            from.RemoveAt(from.Count - 1);
            if (target != current && Go(target, remember: false))
            {
                to.Add(current);
                return true;
            }
        }

        return false;
    }

    /// <summary>Shows the folder above <see cref="Folder"/>; false at a root.</summary>
    public bool GoUp() => VfsPath.ParentOf(Folder) is { } parent && !IsRoot(Folder) && Navigate(parent);

    /// <summary>Whether there is a folder above <see cref="Folder"/> to go to.</summary>
    public bool CanGoUp => !IsRoot(Folder);

    /// <summary>
    /// Opens the folder that holds <paramref name="path"/> and selects it, and has the panel scroll to it (<see cref="TakeReveal"/>): <i>Show in assets</i>. False when the file is not one the browser lists (it is gone, or in the import cache).
    /// </summary>
    public bool Reveal(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!VfsPath.TryParse(path, out string canonical, out _) || Files is not { } files || !files.Exists(canonical) || IsInCache(canonical) || !Navigate(VfsPath.DirectoryOf(canonical)))
        {
            return false;
        }

        Refresh();
        if (_entries.Any(e => e.Path == canonical))
        {
            Select([canonical]);
            _reveal = canonical;
            return true;
        }

        return false;
    }

    /// <summary>The path <see cref="Reveal"/> asked the panel to scroll to, once.</summary>
    public string? TakeReveal()
    {
        string? path = _reveal;
        _reveal = null;
        return path;
    }

    // ---- How it looks --------------------------------------------------------------------------------------------------------------

    /// <summary>Grid or list.</summary>
    public BrowserView View
    {
        get => _view;
        set
        {
            if (_view != value)
            {
                _view = value;
                Version++;
            }
        }
    }

    private BrowserView _view = BrowserView.Grid;

    /// <summary>The size of a tile in the grid, in points (<see cref="MinTile"/> to <see cref="MaxTile"/>; a value outside is brought into the range).</summary>
    public float TileSize
    {
        get => _tile;
        set => _tile = float.IsFinite(value) ? Math.Clamp(value, MinTile, MaxTile) : _tile;
    }

    /// <summary>The text a name must contain (not case-sensitive) to be listed; empty lists everything. It applies to the folder shown.</summary>
    public string Filter
    {
        get => _filter;
        set
        {
            value ??= "";
            if (value != _filter)
            {
                _filter = value;
                Touch();
            }
        }
    }

    /// <summary>What the files are ordered by.</summary>
    public BrowserSort Sort
    {
        get => _sort;
        set
        {
            if (value != _sort)
            {
                _sort = value;
                Touch();
            }
        }
    }

    /// <summary>The order of the files is reversed (folders stay in name order).</summary>
    public bool Descending
    {
        get => _descending;
        set
        {
            if (value != _descending)
            {
                _descending = value;
                Touch();
            }
        }
    }

    /// <summary>A sentence about what the last operation did or why it did not (a name that is taken, a file that could not be written); empty when there is none. The panel shows it under the list until the next operation.</summary>
    public string Notice { get; private set; } = "";

    /// <summary>Clears <see cref="Notice"/>.</summary>
    public void ClearNotice() => Notice = "";

    // ---- The rows ------------------------------------------------------------------------------------------------------------------

    /// <summary>The rows of <see cref="Folder"/>: folders first (by name), then the files in the order of <see cref="Sort"/>, each file followed by its sub-assets when it is expanded (<see cref="Expand"/>); only the names that contain <see cref="Filter"/>.</summary>
    public IReadOnlyList<BrowserEntry> Entries
    {
        get
        {
            Refresh();
            return _entries;
        }
    }

    /// <summary>The folders directly inside <paramref name="folder"/> that the browser lists, by name: what the tree on the left shows below it. Kept until the files change.</summary>
    public IReadOnlyList<string> Subfolders(string folder)
    {
        ArgumentNullException.ThrowIfNull(folder);
        Refresh();
        if (Files is not { } files)
        {
            return [];
        }

        if (!_subfolders.TryGetValue(folder, out List<string>? list))
        {
            list = [.. Directories(files, folder)];
            _subfolders[folder] = list;
        }

        return list;
    }

    /// <summary>Tells the browser the time (seconds, any monotonic clock): a list older than <see cref="RefreshSeconds"/> is made again when it is next read. The panel calls it every frame.</summary>
    public void Tick(double now)
    {
        _now = now;
        TakeReimportOutcome();
        if (now - _builtAt > RefreshSeconds)
        {
            _dirty = true;
        }
    }

    /// <summary>Forgets the rows, the statuses and the index of what was imported: the files changed.</summary>
    public void Invalidate()
    {
        _dirty = true;
        _seenVersion = -1;
    }

    internal VirtualFileSystem? Files => _project.Session.Files;

    internal AssetDatabase? Assets => _project.Session.World.Assets;

    private void Touch()
    {
        _dirty = true;
        Version++;
    }

    private void Refresh()
    {
        object session = _project.Session;
        bool changed = _seenVersion != _project.AssetsVersion || !ReferenceEquals(session, _seenSession);
        if (!changed && !_dirty)
        {
            return;
        }

        if (changed)
        {
            // The files changed (or the session is another one): what was learned about them is looked at again.
            _statuses.Clear();
            _subfolders.Clear();
            _seenVersion = _project.AssetsVersion;
            _seenSession = session;
            if (!ReferenceEquals(session, _importerSession))
            {
                _importer = null;
                _importerSession = null;
            }

            if (!_project.ImportGate.IsHeld)
            {
                LoadIndex();
            }
        }

        Rebuild();
        _dirty = false;
        _builtAt = _now;
        Version++;
    }

    // What the last import made beside each artifact, from the project's import index. Not read while an import job holds the index.
    private void LoadIndex()
    {
        var subAssets = new Dictionary<string, IReadOnlyList<ImportedSubAsset>>(StringComparer.Ordinal);
        var owners = new Dictionary<string, string>(StringComparer.Ordinal);
        if (Files is { } files)
        {
            try
            {
                foreach (ImportEntry entry in AssetImporter.LoadIndex(files))
                {
                    if (entry.SubAssets.Count > 0)
                    {
                        string source = "res://" + entry.Source;
                        subAssets[source] = entry.SubAssets;
                        foreach (ImportedSubAsset sub in entry.SubAssets)
                        {
                            owners["res://" + sub.Path] = source;
                        }
                    }
                }
            }
            catch (Exception e) when (e is IOException or ContentException or UnauthorizedAccessException)
            {
                Log.Warn("Editor", $"The import index could not be read: {e.Message}");
            }
        }

        _subAssets = subAssets;
        _ownerOf = owners;
    }

    private void Rebuild()
    {
        if (Files is not { } files)
        {
            _entries = [];
            return;
        }

        // The folder may be gone (deleted by hand, a package that does not load any more): the nearest one above it stands in.
        while (!IsRoot(_folder) && (!files.DirectoryExists(_folder) || IsInCache(_folder)))
        {
            _folder = VfsPath.ParentOf(_folder) ?? "res://";
        }

        List<string> subfolders = Directories(files, _folder);
        List<string> names = Safe(() => files.EnumerateFiles(_folder));
        var rows = new List<BrowserEntry>();
        foreach (string directory in subfolders)
        {
            string name = VfsPath.FileName(directory);
            if (Matches(name))
            {
                rows.Add(new BrowserEntry(directory, name, BrowserRowKind.Folder, null, "Folder", BrowserIcon.Folder, 0, CanWriteAt(directory + "/x")) { Modified = ModifiedOf(directory) });
            }
        }

        var found = new List<BrowserEntry>();
        var terrainMaps = new Weft.Content.Terrain.TerrainMapFinder(files);
        foreach (string file in names)
        {
            string name = VfsPath.FileName(file);
            if (name.StartsWith('.') || name.EndsWith(ImportSidecar.Suffix, StringComparison.OrdinalIgnoreCase) || !Matches(name))
            {
                continue;
            }

            AssetFormat? format = AssetFormats.Find(file);
            bool terrainMap = terrainMaps.IsMap(file);   // a map of a terrain is a PNG that no importer takes
            found.Add(new BrowserEntry(file, name, BrowserRowKind.File, format, terrainMap ? "Terrain map" : BrowserEntry.KindLabelOf(format, name), BrowserEntry.IconOf(format), SizeOf(files, file), CanWriteAt(file)) { Modified = ModifiedOf(file) });
        }

        found.Sort(CompareFiles);
        foreach (BrowserEntry file in found)
        {
            rows.Add(file);
            if (_expanded.Contains(file.Path) && _subAssets.TryGetValue(file.Path, out IReadOnlyList<ImportedSubAsset>? subs))
            {
                foreach (ImportedSubAsset sub in subs)
                {
                    string path = "res://" + sub.Path;
                    if (!files.FileExists(path))
                    {
                        continue;
                    }

                    AssetFormat? format = AssetFormats.Find(path);
                    string label = sub.Name.Length > 0 ? sub.Name : VfsPath.FileName(path);
                    rows.Add(new BrowserEntry(path, label, BrowserRowKind.SubAsset, format, BrowserEntry.KindLabelOf(format, label), BrowserEntry.IconOf(format), SizeOf(files, path), false, file.Path));
                }
            }
        }

        _entries = rows;

        // What is selected and no longer listed (deleted, filtered out, renamed) drops out.
        HashSet<string> present = [.. rows.Select(r => r.Path)];
        if (_selected.RemoveAll(p => !present.Contains(p)) > 0)
        {
            if (_active is not null && !present.Contains(_active))
            {
                _active = _selected.Count > 0 ? _selected[^1] : null;
            }

            SelectionChanged?.Invoke();
        }
    }

    private bool Matches(string name) => _filter.Length == 0 || name.Contains(_filter, StringComparison.OrdinalIgnoreCase);

    private int CompareFiles(BrowserEntry a, BrowserEntry b)
    {
        int byName = StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
        if (byName == 0)
        {
            byName = StringComparer.Ordinal.Compare(a.Name, b.Name);
        }

        int order = _sort switch
        {
            BrowserSort.Kind => StringComparer.OrdinalIgnoreCase.Compare(a.KindLabel, b.KindLabel),
            BrowserSort.Size => a.Size.CompareTo(b.Size),
            BrowserSort.Date => b.Modified.CompareTo(a.Modified),
            _ => 0,
        };
        order = order != 0 ? order : byName;
        return _descending ? -order : order;
    }

    private DateTime ModifiedOf(string path)
    {
        try
        {
            if (PhysicalPathOf(path) is { } physical)
            {
                DateTime time = File.GetLastWriteTimeUtc(physical);
                return time.Year < 1700 ? DateTime.MinValue : time;      // a file that is not there reads as 1601
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // No date: the file system cannot say.
        }

        return DateTime.MinValue;
    }

    private static long SizeOf(VirtualFileSystem files, string path)
    {
        try
        {
            if (files.TryGetPhysicalPath(path) is { } physical)
            {
                return new FileInfo(physical).Length;
            }

            using Stream stream = files.OpenRead(path);
            return stream.CanSeek ? stream.Length : 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or VfsException)
        {
            return 0;
        }
    }

    /// <summary>The folders of <paramref name="folder"/> the browser lists, as paths without a slash at the end, in name order.</summary>
    private static List<string> Directories(VirtualFileSystem files, string folder) =>
        [.. Safe(() => files.EnumerateDirectories(folder)).Select(d => Canonical(d)).Where(d => !IsHiddenFolder(d)).Order(StringComparer.OrdinalIgnoreCase).ThenBy(d => d, StringComparer.Ordinal)];

    private static List<string> Safe(Func<List<string>> list)
    {
        try
        {
            return list();
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    // ---- What is hidden --------------------------------------------------------------------------------------------------------------

    // No slash at the end, except a scheme's root (res://).
    private static string Canonical(string path) => path.EndsWith("://", StringComparison.Ordinal) ? path : path.TrimEnd('/');

    /// <summary>A scheme's root or a mounted package's root: where <see cref="GoUp"/> stops.</summary>
    public static bool IsRoot(string folder) =>
        folder.EndsWith("://", StringComparison.Ordinal) || (folder.StartsWith("mod://", StringComparison.Ordinal) && folder.TrimEnd('/').IndexOf('/', "mod://".Length) < 0);

    /// <summary>
    /// Whether <paramref name="folder"/> is the import cache of a root (<c>res://imported</c>, <c>mod://id/imported</c>) or of a package that lives under <c>res://</c> (<c>res://packages/id/imported</c>), or has a dot as
    /// the first character of its name. These are not listed and nothing in them is offered for any operation.
    /// </summary>
    public static bool IsHiddenFolder(string folder)
    {
        folder = Canonical(folder);
        string name = VfsPath.FileName(folder);
        if (name.StartsWith('.'))
        {
            return true;
        }

        return name == AssetImporter.CacheFolder && VfsPath.ParentOf(folder) is { } parent && (IsRoot(parent) || IsPackageFolder(parent));
    }

    /// <summary>Whether <paramref name="path"/> is, or is inside, a cache folder (see <see cref="IsHiddenFolder"/>) or a hidden folder.</summary>
    public static bool IsInCache(string path)
    {
        string current = Canonical(path);
        while (true)
        {
            if (IsHiddenFolder(current))
            {
                return true;
            }

            if (VfsPath.ParentOf(current) is not { } parent || parent == current)
            {
                return false;
            }

            current = Canonical(parent);
        }
    }

    // res://packages/id and res://dev_mods/id: a package that is a folder of the game.
    private static bool IsPackageFolder(string folder)
    {
        if (!folder.StartsWith("res://", StringComparison.Ordinal))
        {
            return false;
        }

        string[] parts = folder["res://".Length..].Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 2 && s_packageFolders.Contains(parts[0], StringComparer.Ordinal);
    }

    // ---- Sub-assets ------------------------------------------------------------------------------------------------------------------

    /// <summary>Whether the file at <paramref name="path"/> has files that an import made from it and keeps beside its artifact (a model's textures), which the browser can show under it.</summary>
    public bool HasSubAssets(string path)
    {
        Refresh();
        return _subAssets.ContainsKey(path);
    }

    /// <summary>Whether the sub-assets of <paramref name="path"/> are shown under it.</summary>
    public bool IsExpanded(string path) => _expanded.Contains(path);

    /// <summary>Shows or hides the sub-assets of <paramref name="path"/> under it.</summary>
    public void SetExpanded(string path, bool expanded)
    {
        if (expanded ? _expanded.Add(path) : _expanded.Remove(path))
        {
            Touch();
        }
    }

    /// <summary>The path of the asset a file in the import cache was made from (a sub-asset), or null when the file is not one.</summary>
    public string? OwnerOf(string path)
    {
        Refresh();
        return _ownerOf.GetValueOrDefault(path);
    }

    // ---- Import status ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Where the import of the file at <paramref name="path"/> stands, or null when it has not been looked at since the files last changed (see <see cref="ComputeStatuses"/>). <see cref="AssetStatus.NotImportable"/> is
    /// a file no importer takes: an authored document, a script.
    /// </summary>
    public AssetStatus? StatusOf(string path)
    {
        Refresh();
        return _statuses.TryGetValue(path, out AssetStatus status) ? status : null;
    }

    /// <summary>
    /// Looks at the import status of up to <paramref name="budget"/> of the rows that have none yet, in the order they are listed. Looking at one reads the file and hashes it, so the panel gives a few every frame instead of
    /// all of a big folder at once. Nothing is looked at while an import job holds the index. Returns how many were looked at; 0 when every row has its status.
    /// </summary>
    public int ComputeStatuses(int budget)
    {
        Refresh();
        if (_project.ImportGate.IsHeld || Files is not { } files)
        {
            return 0;
        }

        if (_importer is null || !ReferenceEquals(_importerSession, _project.Session))
        {
            _importer = new AssetImporter(files, _project.Importers);
            _importerSession = _project.Session;
        }

        int done = 0;
        foreach (BrowserEntry entry in _entries)
        {
            if (done >= budget)
            {
                break;
            }

            if (entry.Kind != BrowserRowKind.File || _statuses.ContainsKey(entry.Path))
            {
                continue;
            }

            done++;
            _statuses[entry.Path] = StatusOfFile(entry.Path);
        }

        return done;
    }

    private AssetStatus StatusOfFile(string path)
    {
        if (!path.StartsWith("res://", StringComparison.Ordinal) || _importer is null)
        {
            return AssetStatus.NotImportable;
        }

        try
        {
            return _importer.StatusOf(path["res://".Length..]);
        }
        catch (Exception e) when (e is IOException or ContentException or UnauthorizedAccessException)
        {
            Log.Warn("Editor", $"{path}: its import status could not be read: {e.Message}");
            return AssetStatus.Stale;
        }
    }

    /// <summary>Whether <paramref name="path"/> can be imported again now: an importer takes it, nothing else is importing and the game is not playing.</summary>
    public bool CanReimport(string path) =>
        !_project.IsPlaying && !_project.ImportBusy && StatusOf(path) is { } status && status != AssetStatus.NotImportable;

    /// <summary>
    /// Imports the file at <paramref name="path"/> again, whether or not it changed: starts it on a worker thread (<see cref="EditorProject.TryStartReimport"/>: the editor stays responsive and holds the importer's gate
    /// until it ends) and returns at once. Returns false, with the reason in <see cref="Notice"/>, when it was refused; how it ended is put in <see cref="Notice"/> by <see cref="Tick"/> when it has.
    /// </summary>
    public bool Reimport(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!CanReimport(path) || !path.StartsWith("res://", StringComparison.Ordinal))
        {
            Notice = _project.IsPlaying ? "Stop the game before importing." : _project.ImportBusy ? "An import is running: try again when it has ended." : $"{VfsPath.FileName(path)} is not something an importer takes.";
            return false;
        }

        if (!_project.TryStartReimport(path, out string? problem))
        {
            Notice = problem ?? "The import could not be started.";
            return false;
        }

        _reimportSeen = _project.LastReimport?.Number ?? 0;
        _reimporting = path;
        Notice = $"Importing {VfsPath.FileName(path)}...";
        return true;
    }

    // The re-import this browser started, and the outcome it has already told of: Tick puts a new outcome in the notice.
    private string? _reimporting;
    private int _reimportSeen;

    private void TakeReimportOutcome()
    {
        if (_reimporting is not null && _project.LastReimport is { } outcome && outcome.Number > _reimportSeen)
        {
            _reimportSeen = outcome.Number;
            _reimporting = null;
            Notice = outcome.Message;
            Touch();
        }
    }

    /// <summary>What the dot on a file's tile says, as a sentence for its tooltip: where the import of the file stands and what to do about it; empty for a file that is not imported at all.</summary>
    public static string StatusDescription(AssetStatus? status) => status switch
    {
        AssetStatus.UpToDate => "Imported: the imported copy is up to date.",
        AssetStatus.Stale => "Changed since it was imported: right-click it and choose Re-import to update the imported copy.",
        AssetStatus.NotImported => "Not imported yet: right-click it and choose Re-import to make the imported copy.",
        _ => "",
    };

    /// <summary>The line at the bottom of the panel: how many rows the folder has, and how many are selected (<c>12 items, 2 selected</c>).</summary>
    public string Summary
    {
        get
        {
            string items = Plural.Of(Entries.Count(e => !e.IsSubAsset), "item");
            return Selected.Count > 0 ? $"{items}, {Selected.Count} selected" : items;
        }
    }

    /// <summary>The text of the status badge of a row: empty for what is not imported at all, <c>imported</c>, <c>changed</c> or <c>not imported</c>.</summary>
    public static string StatusText(AssetStatus? status) => status switch
    {
        AssetStatus.UpToDate => "imported",
        AssetStatus.Stale => "changed",
        AssetStatus.NotImported => "not imported",
        _ => "",
    };

    // ---- Opening ---------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// What a double click does: a folder becomes the one shown, a scene is opened in the editor, a prefab is opened in prefab mode, a visual shader or an animation graph is opened in its graph editor, and a text
    /// source (a script, a Slang shader, an XML, UI or style sheet file, a particle effect) is opened in the operating system's default application for it. A scene or prefab that does not open leaves the open one as it was and says why in
    /// <see cref="Notice"/>, as does a text source that is not a file on disk (one in a pack). Anything else does nothing.
    /// </summary>
    /// <param name="path">The row's path.</param>
    /// <param name="handlers">What the graph editors and the system are asked through; without the one a row needs, it does nothing.</param>
    public OpenOutcome Open(string path, OpenHandlers? handlers = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        BrowserEntry? entry = Entries.FirstOrDefault(e => e.Path == path);
        if (entry is null)
        {
            return OpenOutcome.Nothing;
        }

        if (entry.IsFolder)
        {
            return Navigate(path) ? OpenOutcome.EnteredFolder : OpenOutcome.Nothing;
        }

        if (entry.IsVisualShader && handlers?.OpenVisualShader is { } openShader)
        {
            openShader(path);
            return OpenOutcome.OpenedVisualShader;
        }

        if (entry.IsAnimationGraph && handlers?.OpenAnimationGraph is { } openAnimation)
        {
            openAnimation(path);
            return OpenOutcome.OpenedAnimationGraph;
        }

        if (entry.IsTextSource && handlers?.OpenExternally is { } openExternally)
        {
            if (Files?.TryGetPhysicalPath(path) is not { } physical)
            {
                Notice = $"{path} is not a file on disk, so the system cannot open it.";
                return OpenOutcome.Failed;
            }

            Notice = "";
            openExternally(physical);
            return OpenOutcome.OpenedExternally;
        }

        if (entry.IsPrefab)
        {
            if (_project.IsPlaying)
            {
                Notice = "Stop the game before opening a prefab.";
                return OpenOutcome.Failed;
            }

            if (_project.TryOpenPrefab(path, out string? prefabError))
            {
                Notice = "";
                return OpenOutcome.OpenedPrefab;
            }

            Notice = prefabError ?? $"The prefab {path} could not be opened.";
            return OpenOutcome.Failed;
        }

        if (!entry.IsScene)
        {
            return OpenOutcome.Nothing;
        }

        if (_project.IsPlaying)
        {
            Notice = "Stop the game before opening a scene.";
            return OpenOutcome.Failed;
        }

        if (handlers?.OpenScene is { } openScene)
        {
            Notice = "";
            openScene(path);
            return OpenOutcome.AskedForScene;
        }

        if (_project.Dirty)
        {
            Notice = "Save or discard the changes of the open scene and prefabs before opening a scene.";
            return OpenOutcome.Failed;
        }

        if (_project.TryOpenScene(path, out string? error))
        {
            Notice = "";
            return OpenOutcome.OpenedScene;
        }

        Notice = error ?? $"The scene {path} could not be opened.";
        return OpenOutcome.Failed;
    }

    /// <summary>
    /// What is carried when the row at <paramref name="path"/> is dragged: the whole selection when the row is part of it (<c>ASSETS</c>, one path a line; a single selected row is <c>ASSET</c>), the row alone otherwise.
    /// Sub-assets are carried as their own path (they are what a texture field takes); a folder as its path.
    /// </summary>
    public BrowserDrag DragOf(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        IReadOnlyList<string> paths = _selected.Contains(path) && _selected.Count > 1 ? [.. _selected] : [path];
        return paths.Count == 1 ? new BrowserDrag(BrowserDrag.One, paths[0]) : new BrowserDrag(BrowserDrag.Many, string.Join('\n', paths));
    }

    /// <summary>The seconds on a monotonic clock, for callers that have no frame time.</summary>
    public static double Clock => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
}
