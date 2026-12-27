using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Weft.Content;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Content.Packages;
using Weft.Content.Terrain;
using Weft.Core.Logging;
using Weft.Host;

namespace Weft.Editor.Assets;

/// <summary>What kind of place a reference to an asset that is about to be deleted is.</summary>
public enum ReferenceKind
{
    /// <summary>An attribute of a document that holds the asset's reference (a scene's <c>Model="…"</c>, a material's <c>shader="…"</c>, an attribute in a definition file).</summary>
    Attribute,

    /// <summary>A script or a UI document that names the asset (its path, its UID, or a name relative to the file): those are never rewritten, so this is where to look.</summary>
    Script,

    /// <summary>A path in <c>game.wgam</c> (the entry scene, the icon) or <c>mod.wmod</c> (a script).</summary>
    Manifest,

    /// <summary>Text inside an element of a document, which is not an asset reference the engine follows but that names the path.</summary>
    Text,
}

/// <summary>One place that names an asset that a delete would remove.</summary>
/// <param name="Target">The file that goes (the asset, or a file made from it).</param>
/// <param name="Document">The document or script that names it, as a virtual path.</param>
/// <param name="Line">The line in it.</param>
/// <param name="Element">The element (empty for a script).</param>
/// <param name="Attribute">The attribute (empty for a script and for text).</param>
/// <param name="Kind">What kind of place it is.</param>
public sealed record DeleteReference(string Target, string Document, int Line, string Element, string Attribute, ReferenceKind Kind);

/// <summary>Something the selection holds that cannot be deleted, and why.</summary>
/// <param name="Path">What was refused.</param>
/// <param name="Reason">A sentence for the person.</param>
public sealed record DeleteRefusal(string Path, string Reason);

/// <summary>
/// What deleting a selection would do, worked out before anything is touched: the files and folders that go, what the importer made from them that goes with them, every place that names them, and what stops it.
/// Nothing is deleted by making a plan, and a plan with <see cref="Refused"/> entries is not carried out at all (<see cref="CanDelete"/>): the dialog shows the reasons, and the person selects something else.
/// </summary>
/// <param name="Targets">What was selected (without what is inside another selected folder).</param>
/// <param name="Files">Every file that goes, as virtual paths (the contents of the selected folders included; sidecars not).</param>
/// <param name="Sidecars">The <c>.wimp</c> import settings that go with their files.</param>
/// <param name="Folders">The selected folders and the ones inside them, deepest first, as they are removed.</param>
/// <param name="Artifacts">What the importer made from these files and keeps in <c>imported/</c> (the artifacts and the sub-assets), which the importer removes once the sources are gone.</param>
/// <param name="References">Every place that names a file that goes, except inside the files that go too.</param>
/// <param name="NotChecked">What could not be searched for references (a document that is not well-formed, a limit reached), one sentence each: the list above may be missing something.</param>
/// <param name="Refused">What cannot be deleted, with the reason.</param>
/// <param name="Warnings">Things worth a sentence (a folder that holds a package).</param>
public sealed record DeletePlan(
    IReadOnlyList<string> Targets,
    IReadOnlyList<string> Files,
    IReadOnlyList<string> Sidecars,
    IReadOnlyList<string> Folders,
    IReadOnlyList<string> Artifacts,
    IReadOnlyList<DeleteReference> References,
    IReadOnlyList<string> NotChecked,
    IReadOnlyList<DeleteRefusal> Refused,
    IReadOnlyList<string> Warnings)
{
    /// <summary>The plan can be carried out: something goes and nothing was refused.</summary>
    public bool CanDelete => Refused.Count == 0 && Files.Count + Folders.Count > 0;

    /// <summary>The files and folders that go (not counting sidecars).</summary>
    public int Count => Files.Count + Folders.Count;
}

/// <summary>What carrying out a <see cref="DeletePlan"/> did.</summary>
/// <param name="Deleted">The files and folders that were deleted.</param>
/// <param name="Failed">The ones that were not, with the reason.</param>
/// <param name="ArtifactsRemoved">How many artifacts of the import the importer removed because their source was gone.</param>
/// <param name="Message">A sentence that says what happened.</param>
public sealed record DeleteResult(IReadOnlyList<string> Deleted, IReadOnlyList<(string Path, string Message)> Failed, int ArtifactsRemoved, string Message)
{
    /// <summary>Everything in the plan was deleted.</summary>
    public bool Success => Failed.Count == 0;
}

public sealed partial class AssetBrowserModel
{
    /// <summary>The most files whose references are looked up for one delete: each lookup reads every document of the game, so a folder of thousands is not searched file by file (<see cref="DeletePlan.NotChecked"/> says so).</summary>
    public const int MaxReferenceLookups = 100;

    /// <summary>The most files one delete plan lists; a folder with more is refused (it is probably not what was meant).</summary>
    public const int MaxFilesPerDelete = 50_000;

    /// <summary>The plan the delete dialog shows, or null when no delete waits for an answer.</summary>
    public DeletePlan? PendingDelete { get; private set; }

    /// <summary>Plans the deletion of the selection (<see cref="TopLevel"/>) and keeps it as <see cref="PendingDelete"/> for the dialog. False (with <see cref="Notice"/>) when nothing is selected.</summary>
    public bool BeginDelete()
    {
        IReadOnlyList<string> targets = TopLevel();
        if (targets.Count == 0)
        {
            Notice = "Select what to delete first.";
            return false;
        }

        PendingDelete = PlanDelete(targets);
        return true;
    }

    /// <summary>Closes the delete dialog and deletes nothing.</summary>
    public void CancelDelete() => PendingDelete = null;

    /// <summary>Carries out <see cref="PendingDelete"/>.</summary>
    public DeleteResult? ConfirmDelete()
    {
        if (PendingDelete is not { } plan)
        {
            return null;
        }

        PendingDelete = null;
        return Delete(plan);
    }

    /// <summary>
    /// Works out what deleting <paramref name="paths"/> would do, without doing it. A folder is every file in it and every folder inside it, but a link to a folder is only the link; a file brings its <c>.wimp</c> settings and what the importer made from it, and a terrain its maps. Refused,
    /// with the reason: the import cache and what is in it (<c>imported/</c>: the importer owns it), a sub-asset (it goes with the asset it was made from), a manifest (<c>game.wgam</c>, <c>mod.wmod</c>), the open scene or a
    /// folder that holds it (close it first: <c>New scene</c> or open another), a part of the game that is read-only, and a folder with more than <see cref="MaxFilesPerDelete"/> files.
    /// </summary>
    public DeletePlan PlanDelete(IReadOnlyList<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        IReadOnlyList<string> targets = TopLevelOf(paths.Select(ResolveWritable));    // a package's file is deleted through its res:// path (see WritableAlias)
        var files = new List<string>();
        var sidecars = new List<string>();
        var folders = new List<string>();
        var refused = new List<DeleteRefusal>();
        var warnings = new List<string>();
        if (Files is not { } vfs)
        {
            return new DeletePlan(targets, [], [], [], [], [], [], [new DeleteRefusal("", "The game has no file system.")], []);
        }

        string? open = OpenScene();
        foreach (string target in targets)
        {
            if (Refusal(vfs, target) is { } reason)
            {
                refused.Add(new DeleteRefusal(target, reason));
                continue;
            }

            if (vfs.DirectoryExists(target))
            {
                CollectFolder(vfs, target, files, sidecars, folders, refused, warnings);
            }
            else if (vfs.FileExists(target))
            {
                files.Add(target);
                if (vfs.FileExists(target + ImportSidecar.Suffix))
                {
                    sidecars.Add(target + ImportSidecar.Suffix);
                }
            }
            else
            {
                refused.Add(new DeleteRefusal(target, "It is not there any more."));
            }
        }

        AddTerrainMaps(vfs, files, warnings);
        if (open is not null && Goes(open, files, folders))
        {
            refused.Add(new DeleteRefusal(open, "It is the open scene: open another one or start a new one first, then delete it."));
        }

        foreach (Editing.PrefabStageEntry stage in _project.PrefabStages)
        {
            if (Goes(stage.Path, files, folders))
            {
                refused.Add(new DeleteRefusal(stage.Path, "It is open in prefab mode: close prefab mode first, then delete it."));
            }
        }

        foreach (Graphs.GraphEditorModel graph in _project.Graphs)
        {
            if (Goes(graph.Path, files, folders))
            {
                warnings.Add($"{graph.Path} is open in a graph editor: the graph is closed" + (graph.Dirty ? ", and its unsaved changes are lost." : "."));
            }
        }

        files.Sort(StringComparer.Ordinal);
        folders.Sort((a, b) => string.CompareOrdinal(b, a)); // "res://a/b" after "res://a": deepest first
        HashSet<string> gone = [.. files, .. sidecars];
        List<string> artifacts = ArtifactsOf(vfs, files, out Dictionary<string, IReadOnlyList<ImportedSubAsset>> subAssets);
        List<DeleteReference> references = [];
        List<string> notChecked = [];
        if (refused.Count == 0)
        {
            FindReferences(files, subAssets, gone, references, notChecked);
        }

        return new DeletePlan(targets, files, sidecars, folders, artifacts, references, notChecked, refused, warnings);
    }

    /// <summary>
    /// Deletes what <paramref name="plan"/> lists: each file and then its <c>.wimp</c>, then the folders, deepest first. Then the importer is run so that it removes what it made from the files that are gone (their artifacts,
    /// sub-asset files, entries of the index and of the list of UIDs): nothing in <c>imported/</c> is deleted here. This cannot be undone. Refused (nothing deleted) while the game plays, while an import is running, when the
    /// plan has refusals, and when the open scene is among the files. A file that cannot be deleted stays, and is reported; the others go.
    /// </summary>
    public DeleteResult Delete(DeletePlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (!plan.CanDelete)
        {
            return Done(new DeleteResult([], [], 0, plan.Refused.Count > 0 ? "Nothing was deleted: " + plan.Refused[0].Reason : "There is nothing to delete."));
        }

        if (_project.IsPlaying)
        {
            return Done(new DeleteResult([], [], 0, "Nothing was deleted: stop the game first, its files are open while it runs."));
        }

        if (Files is not { } files)
        {
            return Done(new DeleteResult([], [], 0, "Nothing was deleted: the game has no file system."));
        }

        if (OpenScene() is { } open && Goes(open, plan.Files, plan.Folders))
        {
            return Done(new DeleteResult([], [], 0, $"Nothing was deleted: {open} is the open scene."));
        }

        foreach (Editing.PrefabStageEntry stage in _project.PrefabStages)
        {
            if (Goes(stage.Path, plan.Files, plan.Folders))
            {
                return Done(new DeleteResult([], [], 0, $"Nothing was deleted: {stage.Path} is open in prefab mode."));
            }
        }

        if (!_project.ImportGate.TryEnter())
        {
            return Done(new DeleteResult([], [], 0, "Nothing was deleted: an import is running. Try again when it has ended."));
        }

        var deleted = new List<string>();
        var failed = new List<(string, string)>();
        HashSet<string> sidecars = [.. plan.Sidecars];
        int removed = 0;
        try
        {
            bool needsCleanup = NeedsCleanup(files, plan.Files);
            foreach (string file in plan.Files)
            {
                if (TryDelete(files, file, failed))
                {
                    deleted.Add(file);
                    string sidecar = file + ImportSidecar.Suffix;
                    if (sidecars.Contains(sidecar))
                    {
                        _ = TryDelete(files, sidecar, failed);
                    }
                }
            }

            foreach (string sidecar in plan.Sidecars)
            {
                // The settings of a file that is not in the plan (a folder's leftover: its file is gone already) are deleted too; the ones of a file that could not be deleted stay with it.
                if (files.FileExists(sidecar) && !plan.Files.Contains(sidecar[..^ImportSidecar.Suffix.Length]))
                {
                    _ = TryDelete(files, sidecar, failed);
                }
            }

            foreach (string folder in plan.Folders)
            {
                // A folder with something left in it (a file that could not be deleted) stays.
                if (!files.DirectoryExists(folder) || failed.Any(f => VfsPath.IsUnder(f.Item1, folder)))
                {
                    continue;
                }

                if (!IsFolderLink(folder) && !IsEmpty(folder))
                {
                    failed.Add((folder, "it holds files that were not in the list of what goes: look at them, then delete it again"));
                }
                else if (TryDelete(files, folder, failed))
                {
                    deleted.Add(folder);
                }
            }

            if (needsCleanup)
            {
                removed = Cleanup(files);
            }
        }
        finally
        {
            _project.ImportGate.Exit();
        }

        foreach (Graphs.GraphEditorModel graph in _project.Graphs.Where(graph => !files.FileExists(graph.Path) && Goes(graph.Path, plan.Files, plan.Folders)).ToList())
        {
            _project.CloseGraph(graph);
        }

        _project.NotifyAssetsChanged();
        string message = failed.Count == 0
            ? $"Deleted {Describe(plan)}" + (removed > 0 ? $" and {Plural.Of(removed, "imported file")} made from them." : ".")
            : $"{failed.Count} could not be deleted: {failed[0].Item1} ({failed[0].Item2})";
        return Done(new DeleteResult(deleted, failed, removed, message));
    }

    private DeleteResult Done(DeleteResult result)
    {
        Notice = result.Message;
        if (result.Success)
        {
            Log.Info("Editor", result.Message);
        }
        else
        {
            Log.Warn("Editor", result.Message);
        }

        return result;
    }

    private static string Describe(DeletePlan plan)
    {
        string files = Plural.Of(plan.Files.Count, "file");
        return plan.Folders.Count == 0 ? files : $"{files} and {Plural.Of(plan.Folders.Count, "folder")}";
    }

    // Whether a file goes: it is one of the files, or it is reached through a link to a folder that goes (whose files are not listed).
    private static bool Goes(string path, IReadOnlyList<string> files, IReadOnlyList<string> folders) => files.Contains(path) || folders.Any(folder => VfsPath.IsUnder(path, folder));

    // The maps of a terrain go with it, unless another terrain names them; a map that goes while its terrain stays is said.
    private static void AddTerrainMaps(VirtualFileSystem vfs, List<string> files, List<string> warnings)
    {
        var finder = new TerrainMapFinder(vfs);
        foreach (string map in files.Where(AssetFormats.Terrain.Matches).SelectMany(terrain => TerrainMapFinder.MapsOf(vfs, terrain)).Distinct().ToList())
        {
            if (!files.Contains(map) && vfs.FileExists(map) && finder.TerrainsOf(map).All(files.Contains))
            {
                files.Add(map);
            }
        }

        foreach (string file in files)
        {
            if (finder.TerrainsOf(file).FirstOrDefault(terrain => !files.Contains(terrain)) is { } left)
            {
                warnings.Add($"{file} is a map of {left}, which cannot be loaded without it.");
            }
        }
    }

    // A folder is deleted with all that is in it, so it has to be empty by then: a file may have been added since the plan was made, or have a name that the engine does not list.
    private bool IsEmpty(string folder)
    {
        try
        {
            return PhysicalPathOf(folder) is { } physical && !Directory.EnumerateFileSystemEntries(physical).Any();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool TryDelete(VirtualFileSystem files, string path, List<(string, string)> failed)
    {
        try
        {
            files.Delete(path);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            failed.Add((path, e.Message));
            return false;
        }
    }

    // The importer deletes what it made from a source that is gone: that is its job (AssetImporter.Run), so it is asked to, rather than anything in imported/ being deleted here. It also imports what else changed, as the
    // hot reloader does on every change. Only when some file that goes has an artifact (or sub-assets): a project that was never imported has none, and running it would import the whole project.
    private static bool NeedsCleanup(VirtualFileSystem files, IReadOnlyList<string> deleting)
    {
        HashSet<string> gone = [.. deleting];
        return AssetImporter.LoadIndex(files).Any(e => gone.Contains("res://" + e.Source));
    }

    private static int Cleanup(VirtualFileSystem files)
    {
        try
        {
            ImportReport report = new AssetImporter(files, ScriptSession.Importers).Run();
            foreach ((string source, string message) in report.Failed)
            {
                Log.Warn("Import", $"{source}: {message}");
            }

            return report.Removed.Count;
        }
        catch (Exception e) when (e is IOException or ContentException or UnauthorizedAccessException)
        {
            Log.Warn("Import", $"What was imported from the deleted files could not be cleaned up ({e.Message}): the next import does it.");
            return 0;
        }
    }

    // ---- Planning --------------------------------------------------------------------------------------------------------------------

    private string? OpenScene() => MoveDialogModel.OpenSceneOf(_project);

    private string? Refusal(VirtualFileSystem files, string target)
    {
        if (OwnerOf(target) is { } owner)
        {
            return $"It was made from {VfsPath.FileName(owner)} by the import: it goes when that asset is deleted.";
        }

        if (IsInCache(target))
        {
            return "It is part of the import cache (imported/): the importer makes and removes it. Delete the asset it was made from.";
        }

        if (IsRoot(target))
        {
            return "It is a root of the game's files: it cannot be deleted from here.";
        }

        if (!files.CanWrite(target))
        {
            return ReadOnlyReason(target) ?? "It is read-only: it belongs to a package or a pack.";
        }

        if (AssetFormats.Find(target) is { Kind: AssetFormKind.Manifest } && files.FileExists(target))
        {
            return $"It is the manifest of the game or of a package ({VfsPath.FileName(target)}): the game does not start without it. Delete it in the file manager if you mean to.";
        }

        return null;
    }

    // A link in the game folder, to a folder that may be anywhere (a library that several games share): it is one thing to delete, and what it leads to is not the game's to delete.
    private bool IsFolderLink(string folder) => PhysicalPathOf(folder) is { } physical && DropPlan.IsLink(physical);

    private void CollectFolder(VirtualFileSystem files, string folder, List<string> found, List<string> sidecars, List<string> folders, List<DeleteRefusal> refused, List<string> warnings)
    {
        var pending = new Stack<string>();
        pending.Push(folder);
        int count = 0;
        while (pending.Count > 0)
        {
            string current = pending.Pop();
            folders.Add(current);
            if (IsFolderLink(current))
            {
                warnings.Add($"{current} is a link to a folder: only the link is deleted, and the files it leads to stay where they are. What names a file through the link will not find it.");
                continue;
            }

            foreach (string file in Safe(() => files.EnumerateFiles(current)))
            {
                if (++count > MaxFilesPerDelete)
                {
                    refused.Add(new DeleteRefusal(folder, $"It holds more than {MaxFilesPerDelete} files: delete it in the file manager if you mean to."));
                    return;
                }

                string name = VfsPath.FileName(file);
                if (name.EndsWith(ImportSidecar.Suffix, StringComparison.OrdinalIgnoreCase))
                {
                    sidecars.Add(file);
                }
                else
                {
                    found.Add(file);
                    if (name == PackageManifest.FileName)
                    {
                        warnings.Add($"{current} is a package: its manifest {name} goes with it.");
                    }
                }
            }

            foreach (string directory in Safe(() => files.EnumerateDirectories(current)))
            {
                pending.Push(Canonical(directory));
            }
        }
    }

    // What the importer made from the files that go: their artifacts and sub-assets.
    private static List<string> ArtifactsOf(VirtualFileSystem files, IReadOnlyList<string> deleting, out Dictionary<string, IReadOnlyList<ImportedSubAsset>> subAssets)
    {
        subAssets = new Dictionary<string, IReadOnlyList<ImportedSubAsset>>(StringComparer.Ordinal);
        var artifacts = new List<string>();
        HashSet<string> gone = [.. deleting];
        try
        {
            foreach (ImportEntry entry in AssetImporter.LoadIndex(files).Where(e => gone.Contains("res://" + e.Source)))
            {
                artifacts.Add("res://" + entry.Artifact);
                artifacts.AddRange(entry.SubAssets.Select(s => "res://" + s.Path));
                if (entry.SubAssets.Count > 0)
                {
                    subAssets["res://" + entry.Source] = entry.SubAssets;
                }
            }
        }
        catch (Exception e) when (e is IOException or ContentException)
        {
            Log.Warn("Editor", $"The import index could not be read: {e.Message}");
        }

        artifacts.Sort(StringComparer.Ordinal);
        return artifacts;
    }

    // Every place that names the files that go. AssetReferences.Rewrite with a dry run is the one search that also finds the paths in the manifests, the scripts and the text inside elements, and the documents it could
    // not read; its answer for a rename to a name nothing has is exactly "who names this file".
    private void FindReferences(IReadOnlyList<string> files, Dictionary<string, IReadOnlyList<ImportedSubAsset>> subAssets, HashSet<string> gone, List<DeleteReference> references, List<string> notChecked)
    {
        if (Assets is not { } assets)
        {
            return;
        }

        var seen = new HashSet<(string, string, int, string)>();
        var unreadable = new HashSet<string>(StringComparer.Ordinal);
        List<string> lookups = [.. files.SelectMany(f => subAssets.TryGetValue(f, out IReadOnlyList<ImportedSubAsset>? subs) ? subs.Select(s => "res://" + s.Path).Prepend(f) : [f])];
        if (lookups.Count > MaxReferenceLookups)
        {
            notChecked.Add($"{lookups.Count - MaxReferenceLookups} of {lookups.Count} files were not searched for references: only the first {MaxReferenceLookups} were.");
        }

        foreach (string target in lookups.Take(MaxReferenceLookups))
        {
            RewriteReport report;
            try
            {
                report = AssetReferences.Rewrite(assets, target, target + ".deleted", _project.Session.DefFolders, dryRun: true, includeScripts: true);
            }
            catch (ContentException e)
            {
                notChecked.Add($"{target}: {e.Message}");
                continue;
            }

            void Add(AssetReferenceSite site, ReferenceKind kind)
            {
                if (!gone.Contains(site.Document) && seen.Add((target, site.Document, site.Line, site.Attribute)))
                {
                    references.Add(new DeleteReference(target, site.Document, site.Line, site.Element, site.Attribute, kind));
                }
            }

            foreach (ReferenceChange change in report.Changes)
            {
                Add(change.Site, ReferenceKind.Attribute);
            }

            foreach (AssetReferenceSite site in report.Unchanged)
            {
                Add(site, ReferenceKind.Attribute);
            }

            foreach (AssetReferenceSite site in report.ScriptMentions)
            {
                Add(site, ReferenceKind.Script);
            }

            foreach (AssetReferenceSite site in report.Unrewritable)
            {
                string name = VfsPath.FileName(site.Document);
                Add(site, name == GameManifest.FileName || name == PackageManifest.FileName ? ReferenceKind.Manifest : ReferenceKind.Text);
            }

            foreach (SkippedDocument skipped in report.Skipped.Where(s => !gone.Contains(s.Document)))
            {
                if (unreadable.Add(skipped.Document))
                {
                    notChecked.Add($"{skipped.Document} could not be searched ({skipped.Reason}): it may name these files.");
                }
            }
        }

        references.Sort(static (a, b) =>
        {
            int order = string.CompareOrdinal(a.Document, b.Document);
            return order != 0 ? order : a.Line.CompareTo(b.Line);
        });
    }
}
