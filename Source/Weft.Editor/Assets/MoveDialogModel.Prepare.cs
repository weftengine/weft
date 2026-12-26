using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Weft.Content;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Content.Terrain;

namespace Weft.Editor.Assets;

public sealed partial class MoveDialogModel
{
    /// <summary>The most files one move lists. Each file is one more thing to look for in every document of the game, so a bigger folder is refused (it is probably not what was meant: move it in the file manager).</summary>
    public const int MaxFiles = 500;

    /// <summary>What goes between a name and the random-looking text that makes a temporary name for a rename that only changes case.</summary>
    internal const string TemporaryMarker = ".moving-";

    /// <summary>
    /// Works out what moving the files and folders of <paramref name="requested"/> would do, and does nothing. Each pair is a path and the path it should have; a folder is every file in it, so one preview, and
    /// later one run, covers a whole tree. The files go through <see cref="AssetDatabase.MoveMany"/> with a dry run, which reads each document of the game once for all of them, and its answer is put in order:
    /// every rewrite (document, line, old and new path; a model's textures too), the places that name a file and cannot be rewritten (scripts, <c>game.wgam</c>, <c>mod.wmod</c>, text), the documents that were
    /// skipped, the warnings. What cannot be moved is in <see cref="MovePreview.Refused"/>: a name that is taken (or too close to one that is), a sub-asset (it moves with its model), the import cache, a read-only
    /// place, a manifest, a link, a folder into itself, a name or path that is too long, a file that is not there.
    /// </summary>
    /// <param name="assets">The game's asset database.</param>
    /// <param name="requested">The files and folders and the paths they should have.</param>
    /// <param name="defFolders">The definition folders of the loaded packages (<c>ScriptSession.DefFolders</c>), whose <c>.xml</c> files are searched for references.</param>
    /// <param name="temporarySuffix">The text that makes the temporary names of renames that only change case (a preview and the run after it have to agree on it); null chooses one.</param>
    /// <param name="gameFolder">The game folder on disk, to see which folders are links and how long a path would be; null skips these two checks.</param>
    public static MovePreview Prepare(AssetDatabase assets, IReadOnlyList<(string From, string To)> requested, IReadOnlyList<string>? defFolders = null, string? temporarySuffix = null, string? gameFolder = null)
    {
        ArgumentNullException.ThrowIfNull(assets);
        ArgumentNullException.ThrowIfNull(requested);
        Planner planner = new Planner(assets, defFolders ?? [], temporarySuffix ?? Guid.NewGuid().ToString("N")[..8], gameFolder).Init();
        foreach ((string from, string to) in requested)
        {
            planner.Add(from, to);
        }

        return planner.Build(requested);
    }

    private sealed class Planner(AssetDatabase assets, IReadOnlyList<string> defFolders, string suffix, string? gameFolder)
    {
        private readonly VirtualFileSystem _files = assets.Files;
        private readonly List<(string From, string To)> _folders = [];
        private readonly List<MoveRefusal> _refused = [];
        private readonly List<string> _warnings = [];
        private readonly List<(string Temporary, string Final)> _caseSteps = [];
        private readonly HashSet<string> _sources = new(StringComparer.Ordinal);
        private readonly HashSet<string> _targets = new(StringComparer.Ordinal);
        private readonly HashSet<string> _indexed = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _ownerOfSubAsset = new(StringComparer.Ordinal);
        private readonly List<(string From, string To)> _pending = [];
        private int _noOps;

        public Planner Init()
        {
            try
            {
                foreach (ImportEntry entry in AssetImporter.LoadIndex(_files))
                {
                    _ = _indexed.Add("res://" + entry.Source);
                    foreach (ImportedSubAsset sub in entry.SubAssets ?? [])
                    {
                        _ownerOfSubAsset["res://" + sub.Path] = "res://" + entry.Source;
                    }
                }
            }
            catch (Exception e) when (e is IOException or ContentException or UnauthorizedAccessException)
            {
                _warnings.Add($"The import index could not be read ({e.Message}): a file that an import made from another could not be told from a file of its own.");
            }

            return this;
        }

        // ---- The request -----------------------------------------------------------------------------------------------------------

        public void Add(string rawFrom, string rawTo)
        {
            if (!VfsPath.TryParse(rawFrom, out string from, out string? fromProblem) || !VfsPath.IsVirtual(from))
            {
                _refused.Add(new MoveRefusal(rawFrom, $"That is not a path of the game{(fromProblem is null ? "" : ": " + fromProblem)}."));
                return;
            }

            if (!VfsPath.TryParse(rawTo, out string to, out string? toProblem) || !VfsPath.IsVirtual(to))
            {
                _refused.Add(new MoveRefusal(from, $"{rawTo} is not a path of the game{(toProblem is null ? "" : ": " + toProblem)}."));
                return;
            }

            if (from == to)
            {
                _noOps++;
                return;
            }

            // A move that was cut short (the file is at the new path, its settings or import data are left at the old one) is finished by moving it again: the content layer knows how.
            bool resumed = !_files.Exists(from) && _files.FileExists(to) && (_files.FileExists(from + ImportSidecar.Suffix) || _indexed.Contains(from));
            if (Refusal(from, to, resumed) is { } reason)
            {
                _refused.Add(new MoveRefusal(from, reason));
                return;
            }

            if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
            {
                // Only the case differs: a file system that ignores case has one file there, and a move to "the same" path is refused. The file goes through a temporary name, and the run
                // goes on from there to the name asked for. The marker goes before the extension, so that a file left under the temporary name is still a file of its kind.
                string temporary = VfsPath.Combine(VfsPath.DirectoryOf(to), TemporaryNameOf(VfsPath.FileName(to), _files.DirectoryExists(from)));
                _caseSteps.Add((temporary, to));
                to = temporary;
            }

            if (_files.DirectoryExists(from))
            {
                AddFolder(from, to);
            }
            else
            {
                AddFile(from, to);
            }
        }

        private string TemporaryNameOf(string name, bool folder)
        {
            string extension = folder ? "" : Path.GetExtension(name);
            return name[..^extension.Length] + TemporaryMarker + suffix + extension;
        }

        // What stops the request itself, before the files are looked at one by one; null when it can go on.
        private string? Refusal(string from, string to, bool resumed)
        {
            if (AssetBrowserModel.IsRoot(from))
            {
                return "It is a root of the game's files: it cannot be moved.";
            }

            if (_ownerOfSubAsset.TryGetValue(from, out string? owner))
            {
                return $"It was made from {VfsPath.FileName(owner)} by the import: it moves when that asset moves, and cannot be moved on its own.";
            }

            if (AssetBrowserModel.IsInCache(from) || AssetBrowserModel.IsInCache(to))
            {
                return "The import cache (imported/) is made and kept by the importer: nothing is moved into it or out of it.";
            }

            if (!_files.CanWrite(from))
            {
                return "It is read-only: it belongs to a package or a pack.";
            }

            if (!_files.CanWrite(to))
            {
                return $"{VfsPath.DirectoryOf(to)} is read-only: it belongs to a package or a pack. Move it into the game folder.";
            }

            string name = VfsPath.FileName(to);
            if (name.StartsWith('.'))
            {
                return "A name that starts with a dot is hidden from the game and from the browser.";
            }

            if (!VfsPath.IsValidSegment(name, out string? problem))
            {
                return $"That is not a name every system accepts: {problem}.";
            }

            string? length = AssetNames.LengthProblem(name) ?? (gameFolder is null ? null : AssetNames.PathLengthProblem(gameFolder, to));
            if (length is not null)
            {
                return length;
            }

            if (AssetFormats.Find(from) is { Kind: AssetFormKind.Manifest } && _files.FileExists(from))
            {
                return $"It is the manifest of the game or of a package ({VfsPath.FileName(from)}): the game reads it from where it is, so it is not moved.";
            }

            if (!resumed && !_files.Exists(from))
            {
                return "It is not there any more.";
            }

            if (VfsPath.IsUnder(to, from))
            {
                return "It cannot be moved into itself.";
            }

            if (!resumed && IsLink(from) && _files.DirectoryExists(from))
            {
                return $"{VfsPath.FileName(from)} is a link to another folder: moving it would move the files of what it points to. Move it in the file manager.";
            }

            if (!resumed)
            {
                // A name that is taken, or that a file system which ignores case or accents would take for one that is.
                string directory = VfsPath.DirectoryOf(to);
                if (AssetNames.SiblingClash(_files, directory, name, from) is { } listed)
                {
                    return AssetNames.ClashMessage(name, listed, directory);
                }

                bool sameByCase = string.Equals(from, to, StringComparison.OrdinalIgnoreCase);
                if (!sameByCase && (_files.Exists(to) || _files.FileExists(to + ImportSidecar.Suffix)))
                {
                    return AssetNames.ClashMessage(name, name, directory);
                }
            }

            for (string? above = VfsPath.ParentOf(to); above is not null; above = VfsPath.ParentOf(above))
            {
                if (_files.FileExists(above))
                {
                    return $"{above} is a file: nothing can be made inside it.";
                }
            }

            if (PackageOf(from) != PackageOf(to))
            {
                _warnings.Add($"{VfsPath.FileName(from)} moves from {Describe(PackageOf(from))} to {Describe(PackageOf(to))}: what names it in one will name it in the other (a package that names a file of the game folder, or the other way round, may not find it once the game is shipped).");
            }

            return null;
        }

        private static string PackageOf(string path)
        {
            foreach (string folder in new[] { "packages", "dev_mods" })
            {
                string prefix = "res://" + folder + "/";
                if (path.StartsWith(prefix, StringComparison.Ordinal))
                {
                    int slash = path.IndexOf('/', prefix.Length);
                    return slash < 0 ? path : path[..slash];
                }
            }

            return "";
        }

        private static string Describe(string package) => package.Length == 0 ? "the game folder" : "the package " + VfsPath.FileName(package);

        private bool IsLink(string path)
        {
            if (gameFolder is null || !path.StartsWith("res://", StringComparison.Ordinal))
            {
                return false;
            }

            try
            {
                string physical = Path.Combine(gameFolder, path["res://".Length..].Replace('/', Path.DirectorySeparatorChar));
                return new DirectoryInfo(physical).LinkTarget is not null || new FileInfo(physical).LinkTarget is not null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return true; // what cannot even be inspected is not moved
            }
        }

        private void AddFolder(string from, string to)
        {
            var found = new List<string>();
            var folders = new List<string> { from };
            var strays = new List<string>();
            var pending = new Stack<string>();
            pending.Push(from);
            try
            {
                while (pending.Count > 0)
                {
                    string current = pending.Pop();
                    foreach (string file in _files.EnumerateFiles(current))
                    {
                        string name = VfsPath.FileName(file);
                        bool sidecar = name.EndsWith(ImportSidecar.Suffix, StringComparison.OrdinalIgnoreCase);
                        if (sidecar && _files.FileExists(file[..^ImportSidecar.Suffix.Length]))
                        {
                            continue; // it goes with its file
                        }

                        if (sidecar || name.StartsWith('.') || AssetBrowserModel.IsInCache(file))
                        {
                            strays.Add(sidecar ? name + " (the settings of a file that is gone)" : name);
                            continue;
                        }

                        found.Add(file);
                        if (found.Count > MaxFiles)
                        {
                            _refused.Add(new MoveRefusal(from, $"It holds more than {MaxFiles} files: move it in the file manager if you mean to (each is one more thing to look for in every document of the game)."));
                            return;
                        }
                    }

                    foreach (string directory in _files.EnumerateDirectories(current))
                    {
                        string canonical = directory.TrimEnd('/');
                        if (IsLink(canonical))
                        {
                            _refused.Add(new MoveRefusal(from, $"{VfsPath.FileName(canonical)} in it is a link to another folder: moving would move the files of what it points to. Move it in the file manager."));
                            return;
                        }

                        if (AssetBrowserModel.IsInCache(canonical) || VfsPath.FileName(canonical).StartsWith('.'))
                        {
                            strays.Add(VfsPath.FileName(canonical) + "/");
                            continue;
                        }

                        folders.Add(canonical);
                        pending.Push(canonical);
                    }
                }
            }
            catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException or VfsException)
            {
                _refused.Add(new MoveRefusal(from, $"The folder could not be listed: {e.Message}"));
                return;
            }

            if (strays.Count > 0)
            {
                string named = string.Join(", ", strays.Take(5)) + (strays.Count > 5 ? $" and {strays.Count - 5} more" : "");
                if (_caseSteps.Any(s => s.Temporary == to))
                {
                    _refused.Add(new MoveRefusal(from, $"The folder holds {named}, which would stay behind and keep the old name: delete or move them in the file manager first, or rename the folder through another name in two steps."));
                    return;
                }

                _warnings.Add($"{VfsPath.FileName(from)} holds {named}: they stay where they are, and the old folder is left in place with them.");
            }

            foreach (string folder in folders)
            {
                _folders.Add((folder, to + folder[from.Length..]));
            }

            foreach (string file in found)
            {
                AddFile(file, to + file[from.Length..]);
            }
        }

        private void AddFile(string from, string to)
        {
            if (!_sources.Add(from))
            {
                return;
            }

            if (!_targets.Add(to))
            {
                _refused.Add(new MoveRefusal(from, $"Another file moved with it has the name {VfsPath.FileName(to)} in {VfsPath.DirectoryOf(to)}."));
                return;
            }

            if (gameFolder is not null && AssetNames.PathLengthProblem(gameFolder, to) is { } tooLong)
            {
                _refused.Add(new MoveRefusal(from, tooLong));
                return;
            }

            if (_pending.Count >= MaxFiles)
            {
                _refused.Add(new MoveRefusal(from, $"More than {MaxFiles} files: move fewer at once."));
                return;
            }

            _pending.Add((from, to));
        }

        // A terrain names its maps relative to itself: they go where it goes, and one that has to stay with a terrain is not moved away from it.
        private void AddTerrainMaps()
        {
            var finder = new TerrainMapFinder(_files);
            foreach ((string from, string to) in _pending.Where(p => AssetFormats.Terrain.Matches(p.From)).ToList())
            {
                TerrainAsset terrain;
                try
                {
                    terrain = TerrainAsset.Load(_files, from);
                }
                catch (Exception e) when (e is IOException or ContentException or UnauthorizedAccessException)
                {
                    continue;   // a document that cannot be read is reported by the search of the references
                }

                foreach (string file in new[] { terrain.HeightsFile }.Concat(terrain.SplatFiles).Concat(terrain.HolesFile is { } holes ? [holes] : []).Distinct())
                {
                    string map = TerrainAsset.MapPath(from, file);
                    if (TerrainAsset.MapPath(to, file) is { } target && target != map && _files.FileExists(map) && !_sources.Contains(map))
                    {
                        AddFile(map, target);
                    }
                }
            }

            foreach ((string from, string to) in _pending)
            {
                foreach (string terrain in finder.TerrainsOf(from))
                {
                    string now = _pending.Find(p => p.From == terrain) is { To: { } moved } ? moved : terrain;
                    if (TerrainAsset.MapPath(now, VfsPath.FileName(from)) != to)
                    {
                        _refused.Add(new MoveRefusal(from, $"It is a map of {VfsPath.FileName(terrain)}, which finds it beside itself by its name: move the terrain, and its maps go with it."));
                    }
                }
            }
        }

        // ---- The answers -----------------------------------------------------------------------------------------------------------

        public MovePreview Build(IReadOnlyList<(string From, string To)> requested)
        {
            AddTerrainMaps();

            // A name that one move takes and another gives up (a chain, a swap) is not something one run can do safely.
            foreach ((string from, string to) in _pending.Where(p => _sources.Contains(p.To)))
            {
                _refused.Add(new MoveRefusal(from, $"{VfsPath.FileName(to)} is also being moved away: do the moves one after the other."));
            }

            if (_pending.Count == 0 && _folders.Count == 0 && _refused.Count == 0)
            {
                _refused.Add(new MoveRefusal(requested.Count > 0 ? requested[0].From : "", _noOps > 0 ? "It is already there." : "Nothing to move."));
            }

            var changes = new List<MoveChange>();
            var unchanged = new HashSet<string>(StringComparer.Ordinal);
            var mentions = new List<MoveMention>();
            var unrewritable = new List<MoveMention>();
            var skipped = new List<SkippedDocument>();
            var warnings = new List<string>(_warnings);
            var moves = new List<FileMove>();

            // What the person reads says the names asked for, not the temporary ones.
            string Final(string text) => _caseSteps.Aggregate(text, (current, step) => current.Replace(VfsPath.FileName(step.Temporary), VfsPath.FileName(step.Final), StringComparison.Ordinal));

            if (_refused.Count == 0)
            {
                MoveBatchReport? batch = null;
                try
                {
                    batch = assets.MoveMany(_pending, defFolders, dryRun: true);
                }
                catch (ContentException e)
                {
                    _refused.Add(new MoveRefusal(_pending.Count == 1 ? _pending[0].From : "", e.Message));
                }

                if (batch is not null)
                {
                    moves.AddRange(batch.Moves.Select(m => new FileMove(m.From, m.To, m.Files)));
                    Collect(assets, batch, _pending, Final, changes, unchanged, mentions, unrewritable, skipped, warnings);
                }
            }

            return new MovePreview(
                requested,
                moves,
                _folders,
                changes,
                [.. unchanged.Order(StringComparer.Ordinal)],
                mentions,
                unrewritable,
                skipped,
                [.. warnings.Distinct(StringComparer.Ordinal).Select(Final)],
                [.. _refused],
                _caseSteps);
        }

        private static void Collect(AssetDatabase assets, MoveBatchReport batch, List<(string From, string To)> pending, Func<string, string> final, List<MoveChange> changes, HashSet<string> unchanged, List<MoveMention> mentions, List<MoveMention> unrewritable, List<SkippedDocument> skipped, List<string> warnings)
        {
            RewriteReport references = batch.References;
            foreach (ReferenceChange change in references.Changes)
            {
                changes.Add(new MoveChange(change.Site.Document, change.Site.Line, change.Site.Element, change.Site.Attribute, TextOf(change.Site.Value), final(TextOf(change.NewValue))));
            }

            foreach (AssetReferenceSite site in references.Unchanged.Where(u => !IsOwnUid(assets, u)))
            {
                _ = unchanged.Add(site.Document);
            }

            foreach (AssetReferenceSite site in references.ScriptMentions)
            {
                mentions.Add(new MoveMention(site.Document, site.Line, site.Element, site.Attribute, TextOf(site.Value)));
            }

            foreach (AssetReferenceSite site in references.Unrewritable)
            {
                unrewritable.Add(new MoveMention(site.Document, site.Line, site.Element, site.Attribute, TextOf(site.Value)));
            }

            skipped.AddRange(references.Skipped);

            // A move's warnings end with one for each place that cannot be rewritten; those are listed apart, with their line.
            warnings.AddRange(batch.Warnings.Take(Math.Max(0, batch.Warnings.Count - references.Unrewritable.Count)));

            foreach ((string from, string to) in pending)
            {
                string finalTo = final(to);
                AssetFormat? before = AssetFormats.Find(from);
                AssetFormat? after = AssetFormats.Find(finalTo);
                if (before != after && !string.Equals(Path.GetExtension(from), Path.GetExtension(finalTo), StringComparison.OrdinalIgnoreCase))
                {
                    warnings.Add($"{VfsPath.FileName(from)} changes extension: the game will treat it as {after?.Label ?? "a file of no known format"} and not as {before?.Label ?? "a file of no known format"}.");
                }
            }
        }

        private static string TextOf(Weft.Core.Assets.AssetRef value) => value.HasPath ? value.Path : value.Uid.ToString();
    }

    /// <summary>A document names itself by its own UID (a scene has it in its root): that is not a reference to it.</summary>
    internal static bool IsOwnUid(AssetDatabase assets, AssetReferenceSite site) => !site.Value.Uid.IsNone && !site.Value.HasPath && assets.UidOf(site.Document) == site.Value.Uid;
}
