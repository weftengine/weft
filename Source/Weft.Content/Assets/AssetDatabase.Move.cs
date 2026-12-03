using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Content.Packages;
using Weft.Core.Assets;

namespace Weft.Content.Assets;

/// <summary>What <see cref="AssetDatabase.Move"/> did, or in a preview would do.</summary>
/// <param name="From">The asset's old path.</param>
/// <param name="To">Its new path.</param>
/// <param name="Files">The files that moved (or would): the asset, its <c>.wimp</c>, its imported artifact and the files of its import, each by its new path.</param>
/// <param name="References">The documents whose references were rewritten, and the ones that could not be. A document that moved itself is named by the path it had before the move.</param>
/// <param name="Warnings">Things a person should look at: another asset reads this one by relative path, or the import data could not be updated.</param>
/// <param name="Applied">False for a preview: nothing was moved or written.</param>
public sealed record MoveReport(string From, string To, IReadOnlyList<string> Files, RewriteReport References, IReadOnlyList<string> Warnings, bool Applied);

/// <summary>One asset of <see cref="AssetDatabase.MoveMany"/>.</summary>
/// <param name="From">The asset's old path.</param>
/// <param name="To">Its new path.</param>
/// <param name="Files">The files that moved (or would): the asset, its <c>.wimp</c>, its imported artifact and the files of its import, each by its new path.</param>
public sealed record MovedFile(string From, string To, IReadOnlyList<string> Files);

/// <summary>What <see cref="AssetDatabase.MoveMany"/> did, or in a preview would do.</summary>
/// <param name="Moves">Each asset, in the order asked.</param>
/// <param name="References">The documents whose references were rewritten (or would be) for all of them together, and the ones that could not be. A document that moved itself is named by the path it had before the move.</param>
/// <param name="Warnings">Things a person should look at (see <see cref="MoveReport.Warnings"/>).</param>
/// <param name="Applied">False for a preview: nothing was moved or written.</param>
public sealed record MoveBatchReport(IReadOnlyList<MovedFile> Moves, RewriteReport References, IReadOnlyList<string> Warnings, bool Applied);

public sealed partial class AssetDatabase
{
    private const string GameRoot = "res://";

    /// <summary>
    /// Moves or renames the asset at <paramref name="from"/> to <paramref name="to"/> (both in the game folder, <c>res://</c>) and rewrites the documents that name it to say the new path: <see cref="MoveMany"/> of one file,
    /// which says exactly what is done, in what order, and what is left when something fails.
    /// </summary>
    /// <param name="from">The asset's path. It must be a file, and not a <c>.wimp</c> (that follows its asset) or something in <c>imported/</c>.</param>
    /// <param name="to">The new path. Nothing may be there, neither a file nor a folder, and no <c>.wimp</c>.</param>
    /// <param name="defFolders">Virtual folders whose <c>.xml</c> files are searched for references as well as the authored files.</param>
    /// <param name="dryRun">Report what would happen and change nothing.</param>
    /// <param name="allowSkipped">Go on although a writable document could not be used (not well-formed, not UTF-8, too big, cooked…) and its references to the asset will therefore break. By default that refuses the move before anything is written; see <see cref="SkippedDocument.Blocking"/>.</param>
    /// <exception cref="ContentException">See <see cref="MoveMany"/>.</exception>
    public MoveReport Move(string from, string to, IReadOnlyList<string>? defFolders = null, bool dryRun = false, bool allowSkipped = false)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        MoveBatchReport batch = MoveMany([(from, to)], defFolders, dryRun, allowSkipped);
        MovedFile moved = batch.Moves[0];
        return new MoveReport(moved.From, moved.To, moved.Files, batch.References, batch.Warnings, batch.Applied);
    }

    /// <summary>
    /// Moves or renames several assets in one go and rewrites the documents that name them to say the new paths (a document that cannot be rewritten is left as it is and reported, and with <paramref name="allowSkipped"/> false it refuses the
    /// move before anything is written). For each pair, in this order:
    /// <list type="number">
    /// <item>everything that can be checked is checked and every new text is made, before anything is written (a request that is wrong, a document that cannot be used, a plan that is too big: nothing is changed);</item>
    /// <item>the references in the documents (<see cref="AssetReferences.Rewrite"/>: scenes and the definition folders in <paramref name="defFolders"/>) are rewritten, keeping their UIDs, each document once with every reference it holds;</item>
    /// <item>the files move: each asset, its <c>.wimp</c> (so the UID goes with it) and the files its import keeps beside its artifact (a model's textures, <c>imported/models/car.glb/0.wtex</c>: a document that names one by path
    /// says its new path too);</item>
    /// <item>the import data, a cache, is brought up to date: the imported artifact moves to the name the importer would give it, and <c>imported/index.xml</c> and <c>imported/assets.xml</c> are written once for all the assets. If that
    /// cannot be done it is a warning, and the next import repairs it (until then a document that names the artifact by path, which nothing writes, would not find it).</item>
    /// </list>
    /// Step 3 is all or nothing: if a file cannot move, every one that moved is moved back (all of them are tried, whatever fails) and the documents are written as they were, the empty folders the move made are removed, and nothing
    /// is changed. A file that a move would replace (a file of an earlier import at a new path) is not deleted but put aside under a hidden name, and is deleted only when the whole step succeeded; when it fails it is put back.
    /// An asset and its <c>.wimp</c> go back together or not at all: if either cannot return, both stay at the new paths and the exception names both. If a file cannot be moved back, the exception says which files are at their new
    /// paths and which could not be put back; the documents are then corrected to name the files where they are (a file that is at its old path is named by its old path, one at its new path by its new path), or, when that fails
    /// too, the exception says so. Running the same call again then finishes it: a pair whose file is gone from the old path and is at the new one is an asset already moved, whatever is left of its settings or import data, and
    /// what is left is moved. That is believed only when nothing says otherwise: a file at the new path whose UID is not the one the left settings or the list of UIDs (<c>imported/assets.xml</c>) give the asset that was at the old
    /// path is somebody else's, and the move is refused. Only failures that are caught are put back. A process that dies half way (there is no journal) leaves the documents naming the new paths of files that may not have moved
    /// yet, and until the same call is made again a reference that has only a path, to such a file, is wrong; make the same call again, or restore from version control.
    /// <para>
    /// The result is, for references whose path and UID agree and when the batch stays within the limits, what the same moves made one after the other would give (a test compares them). When it could not be guaranteed the batch is
    /// refused before anything changes, with the reason: two pairs with the same UID (copies that were not imported yet), two pairs that spell one file two ways (<c>res://dev_mods/p/x</c> and <c>res://packages/p/x</c> are both <c>mod://p/x</c>),
    /// new paths that differ only by case or one inside another, a new path that is an old path of the list, and a plan of the documents that would take more memory than <see cref="AssetReferences.MaxPlannedBytes"/> (one budget for
    /// the whole batch: move fewer files at once). The limit on the references of a document is per asset.
    /// </para>
    /// </summary>
    /// <param name="moves">Each asset's path and its new one. They must differ, and no new path may be an old one of the others.</param>
    /// <param name="defFolders">Virtual folders whose <c>.xml</c> files are searched for references as well as the authored files.</param>
    /// <param name="dryRun">Report what would happen and change nothing. A document that also moves is named in the report by its old path.</param>
    /// <param name="allowSkipped">Go on although a writable document could not be used (not well-formed, not UTF-8, too big, cooked…) and its references to the assets will therefore break. By default that refuses the move before anything is written; see <see cref="SkippedDocument.Blocking"/>.</param>
    /// <exception cref="ContentException">Something is wrong with the request (a path, a read-only file, a target that exists, a folder: only files are moved here, a folder is moved by moving what is in it), a writable document was skipped and <paramref name="allowSkipped"/> is false, a document changed while it was being prepared, or a write or a move failed. The message says what state is left when it is not the one before the call.</exception>
    public MoveBatchReport MoveMany(IReadOnlyList<(string From, string To)> moves, IReadOnlyList<string>? defFolders = null, bool dryRun = false, bool allowSkipped = false)
    {
        ArgumentNullException.ThrowIfNull(moves);
        if (moves.Count == 0)
        {
            throw new ContentException("There is nothing to move.");
        }

        PreparedBatch batch = AssetReferences.Guard("Preparing the move", () => PrepareMany(moves, defFolders));
        List<MovedFile> moved = [.. batch.Files.Select(f => new MovedFile(f.Source, f.Target, f.Moved))];
        if (dryRun)
        {
            return new MoveBatchReport(moved, batch.Plan.Report, batch.Warnings, Applied: false);
        }

        AssetReferences.RefuseSkipped(batch.Plan.Report, allowSkipped);
        AssetReferences.Apply(files, batch.Plan.Edits);
        List<string> kept = MoveFiles(batch);
        List<string> warnings = [.. batch.Warnings, .. kept, .. UpdateImportData(batch)];
        Refresh();
        return new MoveBatchReport(moved, batch.Plan.Report with { Applied = true }, warnings, Applied: true);
    }

    /// <summary>One file that moves.</summary>
    private enum MoveKind
    {
        Asset,
        Sidecar,
        SubAsset,
    }

    /// <summary>A file of a batch: where it goes, the pair it belongs to and the UID a document may name it by (an asset and a sub-asset are named by documents; a settings file is not).</summary>
    private sealed record FileMove(string From, string To, int Pair, MoveKind Kind, AssetUid Uid);

    /// <summary>
    /// What one asset of a move needs, worked out before the first write. <see cref="Moves"/> are the files to move (the asset, if it is not at the new path already, its settings if they were left, and the files of its import),
    /// <see cref="Leftovers"/> are files at a new path of a sub-asset that an earlier asset of that name left in the cache (they go before the move), and <see cref="SubAssets"/> are the sub-assets of its import at their new paths.
    /// </summary>
    private sealed record PreparedFile(string Source, string Target, List<FileMove> Moves, List<string> Leftovers, ImportEntry? Entry, string? Artifact, List<ImportedSubAsset> SubAssets, List<string> Moved);

    private sealed record PreparedBatch(List<PreparedFile> Files, AssetReferences.ReferencePlan Plan, List<string> Warnings, IReadOnlyList<string>? DefFolders);

    private PreparedBatch PrepareMany(IReadOnlyList<(string From, string To)> requested, IReadOnlyList<string>? defFolders)
    {
        Refresh(); // the files are the truth, and the caller may have changed them since the last question
        ImportIndex index = ImportIndex.Load(files);

        // The request: each pair on its own, then the pairs among themselves. Case is not told apart in what is compared here: a file system that ignores it would take two such names for one.
        var pairs = new List<(string Source, string Target)>(requested.Count);
        var sources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var newPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var newSpellings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach ((string from, string to) in requested)
        {
            (string source, string target) = AssetReferences.CheckMove(files, from, to);
            if (newSpellings.TryGetValue(target, out string? other) && other != target)
            {
                // Deliberate, also on a file system that keeps names apart by case: git on Windows and macOS cannot keep two files whose names differ only by case, and the batch would make them.
                throw new ContentException(
                    $"'{other}' and '{target}' differ only by case. The batch does not make two files like that, even where this file system keeps them apart: git on Windows and macOS (and a game folder copied there) cannot keep both. Give them names that differ by more than case. Nothing was changed.");
            }

            if (!sources.Add(source) || !newPaths.Add(target))
            {
                throw new ContentException($"'{source}' to '{target}': the same file or the same new path is in the request twice (names that differ only in case count as the same: a file system that ignores case would take them for one). Nothing was changed.");
            }

            newSpellings[target] = target;
            pairs.Add((source, target));
        }

        List<List<(string From, string To)>> moveLists = [.. pairs.Select(p => MovesOf(p.Source, p.Target))];
        CheckPairsTogether(pairs, newPaths);

        var moveMap = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach ((string source, string target) in pairs)
        {
            moveMap[source[GameRoot.Length..]] = target[GameRoot.Length..];
        }

        var readers = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (ImportEntry other in index.Entries)
        {
            foreach (string dependency in other.Dependencies)
            {
                if (!readers.TryGetValue(dependency, out List<string>? list))
                {
                    readers[dependency] = list = [];
                }

                list.Add(other.Source);
            }
        }

        var prepared = new List<PreparedFile>(pairs.Count);
        var targets = new List<AssetReferences.MoveTarget>();
        var warnings = new List<string>();
        var removedAt = new Dictionary<string, int>(StringComparer.Ordinal);
        var createdAt = new Dictionary<string, int>(StringComparer.Ordinal);
        var uidOwners = new Dictionary<AssetUid, int>();
        for (int i = 0; i < pairs.Count; i++)
        {
            (string source, string target) = pairs[i];
            ImportEntry? entry = index.Find(source[GameRoot.Length..]);
            AssetUid uid = UidForMove(source, target);
            string? artifact = entry is null ? null : MovedArtifact(entry, source, target);
            var items = new List<FileMove>();
            foreach ((string moveFrom, string moveTo) in moveLists[i])
            {
                bool sidecar = moveFrom.EndsWith(ImportSidecar.Suffix, StringComparison.Ordinal);
                items.Add(new FileMove(moveFrom, moveTo, i, sidecar ? MoveKind.Sidecar : MoveKind.Asset, uid));
                if (sidecar)
                {
                    removedAt[moveFrom] = i;
                    createdAt[moveTo] = i;
                }
            }

            List<string> moved = [.. items.Select(m => m.To)];
            var leftovers = new List<string>();
            var subAssets = new List<ImportedSubAsset>();
            targets.Add(new AssetReferences.MoveTarget(uid, source, target, i));
            ClaimUid(uidOwners, uid, i, pairs);
            if (entry is not null)
            {
                if (artifact != entry.Artifact && files.FileExists(GameRoot + entry.Artifact))
                {
                    removedAt[GameRoot + entry.Artifact] = i;
                    createdAt[GameRoot + artifact] = i;
                    moved.Add(GameRoot + artifact);
                }

                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (ImportedSubAsset sub in entry.SubAssets)
                {
                    string newPath = MovedSubAsset(sub.Path, source, target);
                    subAssets.Add(sub with { Path = newPath });
                    if (newPath == sub.Path || !seen.Add(sub.Path))
                    {
                        continue;
                    }

                    // A document may name an imported file of the asset (a material, the texture of a model) by its path: it follows the asset like the artifact does. The file moves with the asset, in the
                    // step that is put back when something fails.
                    string oldFull = GameRoot + sub.Path;
                    string newFull = GameRoot + newPath;
                    AssetUid subUid = UidOf(oldFull);
                    if (subUid.IsNone)
                    {
                        subUid = UidOf(newFull);
                    }

                    targets.Add(new AssetReferences.MoveTarget(subUid, oldFull, newFull, i));
                    ClaimUid(uidOwners, subUid, i, pairs);
                    if (files.FileExists(oldFull))
                    {
                        if (!files.CanWrite(oldFull) || !files.CanWrite(newFull))
                        {
                            throw new ContentException($"'{oldFull}' or '{newFull}' (a file of the import of '{source}') is in a read-only place: nothing was moved.");
                        }

                        if (files.DirectoryExists(newFull))
                        {
                            throw new ContentException($"'{newFull}' is a folder, and a file of the import of '{source}' would have to go there: nothing was moved.");
                        }

                        if (files.FileExists(newFull))
                        {
                            leftovers.Add(newFull); // left over from an earlier asset with that name; the one that moves is the good one
                        }

                        items.Add(new FileMove(oldFull, newFull, i, MoveKind.SubAsset, subUid));
                        moved.Add(newFull);
                    }
                }
            }

            warnings.AddRange(ImportWarnings(entry, source, target, moveMap, readers));
            prepared.Add(new PreparedFile(source, target, items, leftovers, entry, artifact, subAssets, moved));
        }

        AssetReferences.ReferencePlan plan = AssetReferences.PlanMany(this, targets, defFolders, includeScripts: true, changes: new AssetReferences.FileChanges(removedAt, createdAt), refuseOverBudget: pairs.Count > 1);
        warnings.AddRange(plan.Report.Unrewritable.Select((u, k) => UnrewritableWarning(u, targets[plan.UnrewritableTargets[k]].From)));
        return new PreparedBatch(prepared, plan, warnings, defFolders);
    }

    // Two assets with one UID are copies that were not imported yet: which of them a reference with that UID means depends on which is the first, and that changes as they move. The same moves one after the other would
    // not give what one search gives, so they are not done together.
    private static void ClaimUid(Dictionary<AssetUid, int> owners, AssetUid uid, int pair, List<(string Source, string Target)> pairs)
    {
        if (uid.IsNone)
        {
            return;
        }

        if (!owners.TryAdd(uid, pair) && owners[uid] != pair)
        {
            throw new ContentException(
                $"'{pairs[owners[uid]].Source}' and '{pairs[pair].Source}' have the same UID ({uid}): they are copies that were not imported yet, and moving them together would not give what moving them one after the other does. Import the project to give the copies UIDs of their own, or move them one after the other. Nothing was changed.");
        }
    }

    // What no pair can do alone: the new paths and the old ones of the pairs among themselves, all of it before anything changes.
    private static void CheckPairsTogether(List<(string Source, string Target)> pairs, HashSet<string> newPaths)
    {
        for (int i = 0; i < pairs.Count; i++)
        {
            string target = pairs[i].Target;
            if (pairs.Where((p, j) => j != i).Any(p => string.Equals(p.Source, target, StringComparison.OrdinalIgnoreCase)))
            {
                throw new ContentException($"'{target}' is also being moved away: do the moves one after the other. Nothing was changed.");
            }

            for (string? above = VfsPath.ParentOf(target); above is not null; above = VfsPath.ParentOf(above))
            {
                if (newPaths.Contains(above))
                {
                    throw new ContentException($"'{target}' would be inside '{above}', which is a new path in the request too (a file cannot be a folder). Nothing was changed.");
                }
            }
        }

        // One file may be written two ways (res://dev_mods/p/x and res://packages/p/x are both mod://p/x): a reference in the spelling of two pairs means whichever moves first one after the other.
        var spelled = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int k = 0; k < pairs.Count; k++)
        {
            foreach (string spelling in SpellingsOf(pairs[k].Source).Concat(SpellingsOf(pairs[k].Target)))
            {
                if (!spelled.TryAdd(spelling, k) && spelled[spelling] != k)
                {
                    throw new ContentException(
                        $"'{pairs[spelled[spelling]].Source}' and '{pairs[k].Source}' are spelled the same way somewhere ({spelling}): a reference to it would mean one or the other depending on the order. Do the moves one after the other. Nothing was changed.");
                }
            }
        }
    }

    // ---- The request ------------------------------------------------------------------------------------------------------------------

    // A package's own import cache, res://packages/id/imported/ (or dev_mods): the cache of a package that is imported as a folder of its own.
    private static bool InPackageCache(string relative)
    {
        foreach (string folder in s_packageFolders)
        {
            if (relative.StartsWith(folder, StringComparison.Ordinal))
            {
                int slash = relative.IndexOf('/', folder.Length);
                if (slash > 0 && relative.AsSpan(slash + 1).StartsWith(Import.AssetImporter.CacheFolder + "/", StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsManifestPath(string path) => path == GameRoot + GameManifest.FileName || VfsPath.FileName(path) == PackageManifest.FileName;

    // The UID of the asset being moved: from the file where it is (at the old path, or at the new one when it has moved), or from the .wimp an interrupted move left behind.
    private AssetUid UidForMove(string source, string target)
    {
        AssetUid uid = UidOf(source);
        if (uid.IsNone)
        {
            uid = UidOf(target);
        }

        if (uid.IsNone && files.FileExists(source + ImportSidecar.Suffix))
        {
            uid = ImportSidecar.ReadUid(files.ReadAllText(source + ImportSidecar.Suffix));
        }

        return uid;
    }

    // The asset, and its .wimp when it has one: each moves from the first path to the second. Checks everything that can be checked without changing a file.
    // An asset that is gone from the old path and is at the new one has moved already, whatever is left of it (its settings, its import data): only what is left is moved. That is what finishes a move that was
    // cut short, or a batch of which some had moved.
    private List<(string From, string To)> MovesOf(string source, string target)
    {
        if (!source.StartsWith(GameRoot, StringComparison.Ordinal) || !target.StartsWith(GameRoot, StringComparison.Ordinal))
        {
            throw new ContentException($"Only assets of the game folder ({GameRoot}) can be moved: '{source}' to '{target}'. Packs and mods are read-only.");
        }

        if (source.EndsWith(ImportSidecar.Suffix, StringComparison.Ordinal) || target.EndsWith(ImportSidecar.Suffix, StringComparison.Ordinal))
        {
            throw new ContentException($"An {ImportSidecar.Suffix} follows its asset and cannot be moved on its own: move the asset.");
        }

        if (IsCacheOrHidden(source[GameRoot.Length..]) || IsCacheOrHidden(target[GameRoot.Length..]) || InPackageCache(source[GameRoot.Length..]) || InPackageCache(target[GameRoot.Length..]))
        {
            throw new ContentException($"'{source}' to '{target}': assets are not kept in the import cache ({Import.AssetImporter.CacheFolder}/, also a package's own) or in hidden folders.");
        }

        if (IsManifestPath(source) || IsManifestPath(target))
        {
            throw new ContentException($"'{source}' to '{target}': {GameManifest.FileName} and {PackageManifest.FileName} are read from where they are, not found by their path. They are not assets and are not moved here.");
        }

        for (string? above = VfsPath.ParentOf(target); above is not null; above = VfsPath.ParentOf(above))
        {
            if (above == source || files.FileExists(above))
            {
                throw new ContentException(above == source
                    ? $"'{target}' is inside '{source}', which is a file: nothing was moved."
                    : $"'{above}' is a file, so '{target}' cannot be made inside it: nothing was moved.");
            }
        }

        if (!files.FileExists(source))
        {
            if (files.FileExists(target))
            {
                return ResumedMoves(source, target);
            }

            throw new ContentException(files.DirectoryExists(source)
                ? $"'{source}' is a folder: move the files in it (all of them can go in one call)."
                : $"There is no file at '{source}' to move (is it already at '{target}'?).");
        }

        var moves = new List<(string, string)> { (source, target) };
        if (files.FileExists(source + ImportSidecar.Suffix))
        {
            moves.Add((source + ImportSidecar.Suffix, target + ImportSidecar.Suffix));
        }

        foreach ((string moveFrom, string moveTo) in moves)
        {
            if (files.Exists(moveTo))
            {
                throw new ContentException($"'{moveTo}' already exists: nothing was moved.");
            }

            if (!files.CanWrite(moveFrom) || !files.CanWrite(moveTo))
            {
                throw new ContentException($"'{moveFrom}' or '{moveTo}' is in a read-only place: nothing was moved.");
            }
        }

        if (files.Exists(target + ImportSidecar.Suffix))
        {
            throw new ContentException($"'{target + ImportSidecar.Suffix}' is already there (left over from another asset): nothing was moved.");
        }

        return moves;
    }

    // What is left of a move whose asset is already at the target: its .wimp, when that was left behind. Nothing else to move (the import data is brought up to date after).
    private List<(string From, string To)> ResumedMoves(string source, string target)
    {
        CheckIsTheMovedAsset(source, target);
        var moves = new List<(string, string)>();
        string sidecar = source + ImportSidecar.Suffix;
        if (files.FileExists(sidecar))
        {
            if (files.Exists(target + ImportSidecar.Suffix))
            {
                throw new ContentException($"'{sidecar}' is left over from an earlier move, but '{target + ImportSidecar.Suffix}' exists too: nothing was moved.");
            }

            if (!files.CanWrite(sidecar) || !files.CanWrite(target + ImportSidecar.Suffix))
            {
                throw new ContentException($"'{sidecar}' or '{target + ImportSidecar.Suffix}' is in a read-only place: nothing was moved.");
            }

            moves.Add((sidecar, target + ImportSidecar.Suffix));
        }

        return moves;
    }

    // A file at the new path with nothing at the old one is taken for the asset that moved (an interrupted move, or a list of which some were done). Where something says who the asset was, the file must be that asset: the UID
    // the .wimp left at the old path gives, or else the one the list of UIDs has for the old path, must be the UID of the file at the new path (its header, or its own .wimp). A file with no UID, or an asset about which nothing
    // is recorded, cannot be told from the moved one (nothing records the bytes of a file) and is taken for it, as before.
    private void CheckIsTheMovedAsset(string source, string target)
    {
        AssetUid expected = AssetUid.None;
        string says = "";
        string sidecar = source + ImportSidecar.Suffix;
        if (files.FileExists(sidecar))
        {
            expected = ImportSidecar.ReadUid(files.ReadAllText(sidecar));
            says = $"its settings '{sidecar}' say";
        }

        if (expected.IsNone && Load(files).TryGetValue(source, out AssetUid listed))
        {
            expected = listed;
            says = $"the list of UIDs ({GameRoot}{Import.AssetImporter.CacheFolder}/{ListFileName}) says";
        }

        AssetUid actual = expected.IsNone ? AssetUid.None : UidOf(target);
        if (!actual.IsNone && actual != expected)
        {
            throw new ContentException(
                $"'{target}' is not the asset that was at '{source}': it has the UID {actual} and {says} the one that moved had {expected}. It is somebody else's file, so the references to '{source}' are not moved to it. "
                + "Nothing was changed; choose another new path, or restore the asset.");
        }
    }

    // ---- Moving the files ---------------------------------------------------------------------------------------------------------------

    // Moves the files one after the other (each asset, then its settings, then the files of its import). If one fails, every one moved goes back, the last first, and each undo is tried whatever the others do; then the
    // documents are written as they were. When something cannot go back, the exception says where each file is and the documents are corrected to name the files where they are. What a move replaces (a file of an earlier
    // import) is put aside first and deleted when everything has moved: it is the failure that puts it back. Returns the warnings of the step that follows success (an aside that could not be deleted).
    private List<string> MoveFiles(PreparedBatch batch)
    {
        List<FileMove> items = [.. batch.Files.SelectMany(f => f.Moves)];
        List<string> made = FoldersToMake(items);
        var done = new List<FileMove>();
        var held = new List<(string Original, string Aside)>();
        Exception? failure = null;
        try
        {
            foreach (string leftover in batch.Files.SelectMany(f => f.Leftovers))
            {
                string aside = AsidePath(leftover);
                files.Move(leftover, aside);
                held.Add((leftover, aside));
            }

            foreach (FileMove move in items)
            {
                files.Move(move.From, move.To);
                done.Add(move);
            }
        }
        catch (Exception e)
        {
            // Any exception: a source that is not a folder may throw anything.
            failure = e;
        }

        if (failure is null)
        {
            var warnings = new List<string>();
            foreach ((string original, string aside) in held)
            {
                try
                {
                    files.Delete(aside);
                }
                catch (Exception e)
                {
                    warnings.Add($"The file that was at {original} before the move was kept as {aside}, and could not be deleted ({e.Message}): it is a leftover of an earlier import and can be deleted by hand.");
                }
            }

            return warnings;
        }

        // Every undo is tried. An asset and its settings are put back together or not at all: when one cannot return, the other stays (or goes forward again) with it.
        var atNew = new List<FileMove>();
        var notBack = new List<string>();
        var sidecarStays = new HashSet<int>();
        foreach (FileMove move in Enumerable.Reverse(done))
        {
            if (move.Kind == MoveKind.Asset && sidecarStays.Contains(move.Pair))
            {
                atNew.Add(move);
                continue;
            }

            try
            {
                files.Move(move.To, move.From);
            }
            catch (Exception undo)
            {
                atNew.Add(move);
                notBack.Add($"{move.To} ({undo.Message})");
                if (move.Kind == MoveKind.Sidecar)
                {
                    _ = sidecarStays.Add(move.Pair);
                }
                else if (move.Kind == MoveKind.Asset)
                {
                    SendSidecarForward(done, move.Pair, atNew, notBack);
                }
            }
        }

        string kept = PutAsideBack(held);
        RemoveFolders(made);
        if (atNew.Count == 0)
        {
            List<string> stuck = AssetReferences.Restore(files, batch.Plan.Edits);
            throw new ContentException(stuck.Count == 0 && kept.Length == 0
                ? $"Moving failed ({failure.Message}): the references and the files were put back, nothing was changed."
                : $"Moving failed ({failure.Message}), the files were put back"
                  + (stuck.Count == 0 ? "." : $" and these documents could not be, restore them from version control: {string.Join(", ", stuck)}.") + kept, failure);
        }

        string documents = CorrectDocuments(batch, items.Except(atNew).Where(m => m.Kind != MoveKind.Sidecar));
        string where = string.Join(", ", atNew.Select(m => m.To).Take(10));
        int more = atNew.Count - 10;
        throw new ContentException(
            $"Moving failed ({failure.Message}) and not everything could be put back. At their new paths: {where}{(more > 0 ? $" and {more} more" : "")}. Could not be moved back: {string.Join(", ", notBack)}. {documents}{kept} "
            + "Run the same move again to finish it (what is at its new path is left there), or restore the files from version control.", failure);
    }

    // The asset of a pair cannot go back, and its settings, which were undone first, did: they go forward again, so that the pair is not split. If that fails the settings are at the old path and the asset at the new one,
    // and the exception says so (the same call finishes that).
    private void SendSidecarForward(List<FileMove> done, int pair, List<FileMove> atNew, List<string> notBack)
    {
        FileMove? sidecar = done.Find(m => m.Pair == pair && m.Kind == MoveKind.Sidecar);
        if (sidecar is null || atNew.Contains(sidecar))
        {
            return;
        }

        try
        {
            files.Move(sidecar.From, sidecar.To);
            atNew.Add(sidecar);
        }
        catch (Exception redo)
        {
            notBack.Add($"{sidecar.From} could not be moved forward to {sidecar.To} again ({redo.Message}), so it is at its old path while its asset is at the new one");
        }
    }

    // A name for a file that is put aside: in its folder, hidden, and a temporary one by its ending, as the file source names the files it writes (a hidden file is not an asset, and a leftover of a crash is not mistaken for one).
    private static string AsidePath(string path)
    {
        string name = VfsPath.FileName(path);
        return $"{VfsPath.ParentOf(path)}/.{(name.Length > 100 ? name[..100] : name)}.{Guid.NewGuid():N}.tmp";
    }

    // The files that were put aside go back, the last first. One whose place is taken (a file that could not go back is there) or that cannot move stays aside, and is named.
    private string PutAsideBack(List<(string Original, string Aside)> held)
    {
        var stays = new List<string>();
        foreach ((string original, string aside) in Enumerable.Reverse(held))
        {
            try
            {
                if (files.Exists(original))
                {
                    stays.Add($"{aside} (the file that was at {original}: that place is taken by a file that could not be moved back)");
                    continue;
                }

                files.Move(aside, original);
            }
            catch (Exception e)
            {
                stays.Add($"{aside} (the file that was at {original}: {e.Message})");
            }
        }

        return stays.Count == 0 ? "" : $" Files of an earlier import that the move would have replaced are kept under another name: {string.Join(", ", stays)}.";
    }

    // The documents were written to name the new path of every file; the files that are back at their old paths are named by them again, so that no document names a file that is not there.
    private string CorrectDocuments(PreparedBatch batch, IEnumerable<FileMove> back)
    {
        List<AssetReferences.MoveTarget> reverse = [.. back.Select(m => new AssetReferences.MoveTarget(m.Uid, m.To, m.From, m.Pair))];
        if (reverse.Count == 0)
        {
            return "The documents name the new paths, which these files have.";
        }

        try
        {
            Refresh();
            AssetReferences.ReferencePlan plan = AssetReferences.PlanMany(this, reverse, batch.DefFolders, includeScripts: false);
            AssetReferences.Apply(files, plan.Edits);
            string skipped = plan.Report.Skipped.Count > 0 ? $" These documents could not be used: {string.Join(", ", plan.Report.Skipped.Take(5).Select(s => s.Document))}." : "";
            return $"The documents were corrected to name the files that are back at their old paths.{skipped}";
        }
        catch (Exception e)
        {
            return $"The documents could not be corrected ({e.Message}): some of them name files that are not where they say.";
        }
    }

    // The folders above the new paths that are not there yet, deepest first: the moves make them, and a move that is put back must not leave them empty.
    private List<string> FoldersToMake(List<FileMove> items)
    {
        var folders = new HashSet<string>(StringComparer.Ordinal);
        foreach (FileMove item in items)
        {
            for (string? above = VfsPath.ParentOf(item.To); above is not null && above.Length > GameRoot.Length && !files.DirectoryExists(above); above = VfsPath.ParentOf(above))
            {
                _ = folders.Add(above);
            }
        }

        return [.. folders.OrderByDescending(f => f.Length)];
    }

    private void RemoveFolders(List<string> made)
    {
        foreach (string folder in made)
        {
            try
            {
                if (files.DirectoryExists(folder) && files.EnumerateFiles(folder, "*", recursive: true).Count == 0 && files.EnumerateDirectories(folder).Count == 0)
                {
                    files.Delete(folder);
                }
            }
            catch (Exception)
            {
                // An empty folder that stays is only untidy.
            }
        }
    }

    // ---- The import data ----------------------------------------------------------------------------------------------------------------

    // Where the artifact goes: the importer names it imported/<source><extension>, so it follows its source. Null when the asset was not imported; an unusual name stays where it is.
    private static string? MovedArtifact(ImportEntry entry, string source, string target)
    {
        string oldPrefix = $"{Import.AssetImporter.CacheFolder}/{source[GameRoot.Length..]}";
        return entry.Artifact.StartsWith(oldPrefix, StringComparison.Ordinal)
            ? $"{Import.AssetImporter.CacheFolder}/{target[GameRoot.Length..]}{entry.Artifact[oldPrefix.Length..]}"
            : entry.Artifact;
    }

    // Where a file of the folder the importer made for the asset goes: imported/<source>/<name> follows its source like the artifact does.
    private static string MovedSubAsset(string path, string source, string target)
    {
        string oldPrefix = $"{Import.AssetImporter.CacheFolder}/{source[GameRoot.Length..]}/";
        return path.StartsWith(oldPrefix, StringComparison.Ordinal) ? $"{Import.AssetImporter.CacheFolder}/{target[GameRoot.Length..]}/{path[oldPrefix.Length..]}" : path;
    }

    // A place that names the moved file and that nothing here rewrites: the manifests' paths, and text inside an element.
    private static string UnrewritableWarning(AssetReferenceSite site, string named)
    {
        string where = site.Line > 0 ? $"{site.Document}:{site.Line}" : site.Document;
        return site.Attribute.Length > 0
            ? $"{where}: <{site.Element} {site.Attribute}> names {named}, which moved; edit it by hand, it is not rewritten."
            : $"{where}: the text of <{site.Element}> names {named}, which moved; edit it by hand, element text is not rewritten.";
    }

    // Other assets that read this one (a glTF's image) will not find it under the old path; and an asset that reads others by relative path may not find them from its new folder. Not when the one that reads and
    // the one that is read move together and keep their places to each other (a glTF and its buffer moved with their folder).
    private static List<string> ImportWarnings(ImportEntry? entry, string source, string target, Dictionary<string, string> moveMap, Dictionary<string, List<string>> readers)
    {
        string oldRelative = source[GameRoot.Length..];
        string newRelative = target[GameRoot.Length..];
        var warnings = new List<string>();
        if (readers.TryGetValue(oldRelative, out List<string>? reading))
        {
            foreach (string reader in reading.Where(r => r != oldRelative))
            {
                if (moveMap.TryGetValue(reader, out string? newReader) && RelativeFrom(DirectoryOfRelative(reader), oldRelative) == RelativeFrom(DirectoryOfRelative(newReader), newRelative))
                {
                    continue;
                }

                warnings.Add($"{reader} reads {oldRelative}, which moved: it is out of date and may fail to import until it names the new path.");
            }
        }

        if (entry is { Dependencies.Count: > 0 } && DirectoryOfRelative(oldRelative) != DirectoryOfRelative(newRelative))
        {
            int lost = entry.Dependencies.Count(dependency =>
                !(moveMap.TryGetValue(dependency, out string? newDependency) && RelativeFrom(DirectoryOfRelative(oldRelative), dependency) == RelativeFrom(DirectoryOfRelative(newRelative), newDependency)));
            if (lost > 0)
            {
                warnings.Add($"{oldRelative} reads {lost} other file(s) by relative path (a glTF's buffers and images): from its new folder it may not find them. Move them with it.");
            }
        }

        return warnings;
    }

    private static string DirectoryOfRelative(string relative)
    {
        int slash = relative.LastIndexOf('/');
        return slash < 0 ? "" : relative[..slash];
    }

    // The path of a file from a folder, both relative to the game folder: "../x/y.bin".
    private static string RelativeFrom(string directory, string file)
    {
        string[] folders = directory.Length == 0 ? [] : directory.Split('/');
        string[] parts = file.Split('/');
        int common = 0;
        while (common < folders.Length && common < parts.Length - 1 && folders[common] == parts[common])
        {
            common++;
        }

        return string.Concat(Enumerable.Repeat("../", folders.Length - common)) + string.Join('/', parts[common..]);
    }

    // Brings imported/index.xml and imported/assets.xml up to date for all the pairs, each written once. The files of an import have moved already (they are in the step that is put back); what is left is the
    // artifact and the two lists. They are caches that the next import rebuilds, so a failure is a warning that names the asset, and not an error.
    private List<string> UpdateImportData(PreparedBatch batch)
    {
        var warnings = new List<string>();
        var renamed = new List<(PreparedFile File, string Artifact)>();
        var dropped = new List<PreparedFile>();
        foreach (PreparedFile file in batch.Files.Where(f => f.Entry is not null))
        {
            try
            {
                MoveArtifact(file.Entry!, file.Artifact!);
                RemoveEmptyImportFolder(file.Source);
                renamed.Add((file, file.Artifact!));
            }
            catch (Exception e)
            {
                // The entry is dropped: the artifact is not where an entry says, and the next import makes it again.
                dropped.Add(file);
                warnings.Add($"The imported files of {file.Source} could not be moved ({e.Message}): import the project again to repair them. A document that names one of them by its path will not find it until then.");
            }
        }

        try
        {
            if (renamed.Count > 0 || dropped.Count > 0)
            {
                RenameEntries(renamed, dropped);
            }
        }
        catch (Exception e)
        {
            warnings.Add($"The import index (imported/index.xml) could not be updated for {renamed.Count + dropped.Count} asset(s) ({e.Message}): import the project again to repair it.");
        }

        try
        {
            RenameListRows(batch.Files);
        }
        catch (Exception e)
        {
            warnings.Add($"The list of UIDs (imported/assets.xml) could not be updated ({e.Message}): import the project again to repair it.");
        }

        return warnings;
    }

    private void MoveArtifact(ImportEntry entry, string artifact)
    {
        if (artifact == entry.Artifact || !files.FileExists(GameRoot + entry.Artifact))
        {
            return;
        }

        // An artifact left over from an earlier asset with that name is replaced by the one that moves, the good one: it is put aside first and deleted when the artifact is there, and put back when it cannot move.
        string target = GameRoot + artifact;
        string? aside = null;
        if (files.FileExists(target))
        {
            aside = AsidePath(target);
            files.Move(target, aside);
        }

        try
        {
            files.Move(GameRoot + entry.Artifact, target);
        }
        catch (Exception e)
        {
            if (aside is not null)
            {
                string kept = PutAsideBack([(target, aside)]);
                if (kept.Length > 0)
                {
                    throw new IOException($"{e.Message}.{kept}", e);
                }
            }

            throw;
        }

        if (aside is not null)
        {
            try
            {
                files.Delete(aside);
            }
            catch (Exception)
            {
                // A hidden temporary file that stays is only untidy.
            }
        }
    }

    // The old folder of the import cache goes when its files have all moved out of it.
    private void RemoveEmptyImportFolder(string source)
    {
        string oldFolder = $"{GameRoot}{Import.AssetImporter.CacheFolder}/{source[GameRoot.Length..]}";
        if (files.DirectoryExists(oldFolder) && files.EnumerateFiles(oldFolder, "*", recursive: true).Count == 0)
        {
            files.Delete(oldFolder);
        }
    }

    private void RenameEntries(List<(PreparedFile File, string Artifact)> renamed, List<PreparedFile> dropped)
    {
        ImportIndex index = ImportIndex.Load(files);
        var gone = new HashSet<string>(StringComparer.Ordinal);
        var entries = new List<ImportEntry>();
        foreach ((PreparedFile file, string artifact) in renamed)
        {
            string newRelative = file.Target[GameRoot.Length..];
            _ = gone.Add(file.Source[GameRoot.Length..]);
            _ = gone.Add(newRelative);
            entries.Add(new ImportEntry(newRelative, artifact, file.Entry!.Key, file.Entry.Dependencies, file.SubAssets));
        }

        foreach (PreparedFile file in dropped)
        {
            _ = gone.Add(file.Source[GameRoot.Length..]);
            _ = gone.Add(file.Target[GameRoot.Length..]);
        }

        ImportIndex.Save(files, index.Entries.Where(e => !gone.Contains(e.Source)).Concat(entries).OrderBy(e => e.Source, StringComparer.Ordinal));
    }

    // The project's list of UIDs is only changed if there is one; a project that was never imported does not get one from a move.
    private void RenameListRows(List<PreparedFile> prepared)
    {
        if (!files.FileExists(GameRoot + Import.AssetImporter.CacheFolder + "/" + ListFileName))
        {
            return;
        }

        Dictionary<string, AssetUid> rows = Load(files);
        bool changed = false;
        foreach (PreparedFile file in prepared)
        {
            if (rows.Remove(file.Source, out AssetUid uid))
            {
                rows[file.Target] = uid;
                changed = true;
            }

            if (file.Entry is null)
            {
                continue;
            }

            for (int i = 0; i < file.Entry.SubAssets.Count; i++)
            {
                if (file.SubAssets[i].Path != file.Entry.SubAssets[i].Path && rows.Remove(GameRoot + file.Entry.SubAssets[i].Path, out AssetUid sub))
                {
                    rows[GameRoot + file.SubAssets[i].Path] = sub;
                    changed = true;
                }
            }
        }

        if (changed)
        {
            Save(files, rows);
        }
    }
}
