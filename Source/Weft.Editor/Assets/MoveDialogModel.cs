using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Weft.Content;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Xml;
using Weft.Core.Assets;
using Weft.Core.Logging;
using Weft.Ecs;
using Weft.Reflection;

namespace Weft.Editor.Assets;

/// <summary>How a move ended.</summary>
public enum MoveOutcome
{
    /// <summary>Everything that was asked for moved.</summary>
    Moved,

    /// <summary>Refused before anything was done: nothing moved, nothing was saved or written (see <see cref="MoveResult.Message"/>).</summary>
    Refused,

    /// <summary>Nothing moved: the files or documents are not what the preview was made from (they changed while the dialog was open, or saving the open scene added references). The model has made the preview again; look at it and confirm again. The open scene may have been saved.</summary>
    Changed,

    /// <summary>The move started and failed with nothing moved: the files and documents were put back (the message says so, or says what could not be put back). The open scene may have been saved first, and is read again when its file changed.</summary>
    Failed,

    /// <summary>Some files moved and the rest did not: only a rename that changes the case can end like this (the first step is done, the second failed, and the files are under temporary names that the message gives).</summary>
    Partial,
}

/// <summary>What <see cref="MoveDialogModel.Apply"/> did.</summary>
/// <param name="Outcome">How it ended.</param>
/// <param name="Moved">The files that moved, each as the path it had and the path it has.</param>
/// <param name="NotMoved">The files that were to move and did not.</param>
/// <param name="Failure">The failure and its reason (the path is empty when it concerns the move as a whole), or null.</param>
/// <param name="SceneSaved">The open scene had unsaved changes and was saved first.</param>
/// <param name="SceneReloaded">The open scene was read again from its file, because the move rewrote it or made its in-memory references stale (its undo history was cleared).</param>
/// <param name="Message">A sentence (or a few) for the person.</param>
public sealed record MoveResult(MoveOutcome Outcome, IReadOnlyList<(string From, string To)> Moved, IReadOnlyList<string> NotMoved, (string Path, string Message)? Failure, bool SceneSaved, bool SceneReloaded, string Message)
{
    /// <summary>Everything moved.</summary>
    public bool Success => Outcome == MoveOutcome.Moved;
}

/// <summary>
/// The question "move these files here, and fix what names them?": what moving or renaming files and folders would do (<see cref="Preview"/>, from <see cref="Prepare"/>), the person's consent where one is needed, and
/// the move itself with the open scene looked after (<see cref="Apply"/>). The browser's rename and drag make one; the dialog draws <see cref="Preview"/> and calls <see cref="Apply"/>. No ImGui here.
/// <para>
/// <b>What a move does.</b> The files go through <see cref="AssetDatabase.MoveMany"/>, one search of the documents for all of them: it rewrites the references in the game's scenes and definition files, keeps their
/// UIDs, moves the <c>.wimp</c> settings and the imported files with each asset, and is all or nothing for the files (a file that cannot move puts back the ones that did, each undo tried, and the documents; if one cannot go back the message says where each file is and the same call finishes it).
/// </para>
/// <para>
/// <b>The open scene.</b> The world in memory, and the undo history, name assets through paths that a move makes stale, and saving them would write a path with no UID. So: a scene with unsaved changes is saved first, but only
/// when the person says so (<see cref="SaveSceneConsent"/>: there is no way to discard a scene's edits in the editor, so a move that needs the file saved is refused without it); after any move that moved a file the
/// undo history is cleared; and the scene is read again from its file when the move rewrote it, or names a moved file by UID alone, or when the file differs from what it was before the move for any reason
/// (its selection is mapped back by entity names). When it only moved itself its path follows it. A scene that was never saved and holds a moved file is refused: save it first. Nothing moves while the game plays or an import runs.
/// </para>
/// </summary>
public sealed partial class MoveDialogModel
{
    private readonly EditorProject _project;
    private readonly string _suffix = Guid.NewGuid().ToString("N")[..8];
    private MovePreview? _preview;
    private string? _sceneUse;

    /// <summary>Asks to move <paramref name="requested"/> (each a file or folder and its new path). Nothing is looked at until <see cref="Preview"/> or <see cref="EnsurePrepared"/> is: reading every document of the game takes a while.</summary>
    public MoveDialogModel(EditorProject project, IReadOnlyList<(string From, string To)> requested)
    {
        _project = project ?? throw new ArgumentNullException(nameof(project));
        Requested = requested ?? throw new ArgumentNullException(nameof(requested));
    }

    /// <summary>What was asked for: paths and the paths they should have.</summary>
    public IReadOnlyList<(string From, string To)> Requested { get; }

    /// <summary>The preview has been made: the dialog can draw it. Until then it shows that it is working.</summary>
    public bool IsPrepared => _preview is not null;

    /// <summary>Makes the preview if it is not made yet (the panel calls it on the frame after it drew "working").</summary>
    public void EnsurePrepared()
    {
        if (_preview is null)
        {
            Refresh();
        }
    }

    /// <summary>What the move would do, as of the last time it was looked at (<see cref="Refresh"/>); made the first time it is asked for.</summary>
    public MovePreview Preview
    {
        get
        {
            EnsurePrepared();
            return _preview!;
        }
    }

    /// <summary>The person has agreed to what <see cref="MovePreview.NeedsConsent"/> lists ("I understand these references will break"). A new preview takes it back.</summary>
    public bool Consent { get; set; }

    /// <summary>The person has agreed that the open scene is saved first (see <see cref="SavesOpenScene"/>). It is not taken back by a new preview.</summary>
    public bool SaveSceneConsent { get; set; }

    /// <summary>
    /// The open scene has a file and unsaved changes, and it moves or names a file that moves (as it is now, or in its file): it has to be saved before anything moves (and its undo history is cleared after), which needs
    /// <see cref="SaveSceneConsent"/>. A scene that has nothing to do with the move keeps its changes, unsaved.
    /// </summary>
    public bool SavesOpenScene
    {
        get
        {
            EnsurePrepared();
            return _project.ScenePath is not null && _project.SceneDirty
                && (_sceneUse is not null || (OpenSceneOf(_project) is { } scene && (Preview.Documents.Contains(scene) || Preview.Moves.Any(m => m.From == scene))));
        }
    }

    /// <summary>What moves was made a moment ago and is given its first name: nothing can name it yet, so the undo history is kept (every other move clears it).</summary>
    public bool KeepsHistory { get; init; }

    /// <summary>The open scene names a file that moves (or the scene moves with them), so it is read again from its file afterwards (its undo history is cleared).</summary>
    public bool ReloadsOpenScene => OpenSceneOf(_project) is { } scene && Preview.Documents.Contains(scene);

    /// <summary>Looks at the files again and makes the preview anew; the consent to what it lists is taken back.</summary>
    public void Refresh()
    {
        _preview = _project.Session.World.Assets is { } assets
            ? Prepare(assets, Requested, _project.Session.DefFolders, _suffix, _project.GameFolder)
            : new MovePreview(Requested, [], [], [], [], [], [], [], [], [new MoveRefusal("", "The game has no asset database.")], []);
        _sceneUse = SceneUse();
        Consent = false;
    }

    /// <summary>
    /// Why the move cannot be carried out now, whatever the person says: the game plays (its files are open), an import runs, something was refused, or the open scene was never saved and holds a file that moves.
    /// Null when nothing stands in the way. The consents are not part of it (<see cref="CanApply"/> is).
    /// </summary>
    public string? Blocker
    {
        get
        {
            if (_project.IsPlaying)
            {
                return "Stop the game first: its files are open while it runs.";
            }

            if (_project.InPrefabMode)
            {
                return "Exit prefab mode before moving or renaming files.";
            }

            if (_project.ImportBusy)
            {
                return "An import is running. Try again when it has ended.";
            }

            if (Preview.Refused.Count > 0)
            {
                return Preview.Refused[0].Reason;
            }

            return !Preview.CanApply ? "There is nothing to move."
                : _project.ScenePath is null && _sceneUse is { } used ? $"The scene you are editing has not been saved and uses {VfsPath.FileName(used)}: save it first (Save as), then move the file." : null;
        }
    }

    /// <summary>The move can be carried out now: nothing stands in the way and each consent that is needed was given.</summary>
    public bool CanApply => Blocker is null && (!Preview.NeedsConsent || Consent) && (!SavesOpenScene || SaveSceneConsent);

    // The file that moves and that the open scene names, when the scene is not what its file says (it has changes, or no file): by path or by UID, read from the scene as the engine would write it, not as a text.
    // The references it holds would be stale: it is saved first, by the person when it has no file yet.
    private string? SceneUse()
    {
        if ((_project.ScenePath is not null && !_project.SceneDirty) || _preview is null || _preview.Moves.Count == 0 || _project.Session.World.Assets is not { } assets)
        {
            return null;
        }

        XmlNode scene;
        try
        {
            scene = XmlNode.Parse(_project.SceneWorld.SaveScene(), "the open scene");
        }
        catch (ContentException)
        {
            return null;
        }

        Dictionary<string, AssetUid> moving = [];
        foreach (FileMove move in _preview.Moves)
        {
            moving[move.From] = assets.UidOf(move.From);
        }

        return FirstUse(scene, moving);
    }

    private static string? FirstUse(XmlNode node, Dictionary<string, AssetUid> moving)
    {
        foreach (XmlProperty attribute in node.Attributes)
        {
            if (!AssetRef.TryParse(attribute.Value, out AssetRef reference) || reference.IsEmpty)
            {
                continue;
            }

            string? path = reference.HasPath && VfsPath.IsVirtual(reference.Path) ? VfsPath.Normalize(AssetPart.FileOf(reference.Path)) : null;
            foreach ((string from, AssetUid uid) in moving)
            {
                if (path == from || (!uid.IsNone && reference.Uid == uid))
                {
                    return from;
                }
            }
        }

        return node.Children.Select(child => FirstUse(child, moving)).FirstOrDefault(found => found is not null);
    }

    // ---- Carrying it out ------------------------------------------------------------------------------------------------------------

    /// <summary>A test seam: called right before the first file moves, after the preview was checked.</summary>
    internal Action? BeforeRun { get; set; }

    /// <summary>A test seam: called when the files have moved (or failed to), before the open scene is looked at again.</summary>
    internal Action? AfterMove { get; set; }

    /// <summary>
    /// Moves the files. Refused with nothing changed (<see cref="MoveOutcome.Refused"/>) while <see cref="Blocker"/> says so, without the consent where one is needed, when another import holds the gate or the open scene
    /// (it has unsaved changes) cannot be saved. Otherwise: the open scene is saved if it has changes; the preview is made again and compared with the one the person saw (<see cref="MoveOutcome.Changed"/> when it
    /// differs, nothing moved); the files move in one <see cref="AssetDatabase.MoveMany"/> (<see cref="MoveOutcome.Failed"/> when it fails: all put back); folders are made and emptied ones removed; the open scene's file
    /// is compared with what it was, the scene is read again if needed, and its undo history is cleared. The import gate is held for all of it, so the hot reloader and an import job wait.
    /// </summary>
    public MoveResult Apply()
    {
        EnsurePrepared();
        _sceneUse = SceneUse();   // the scene may have changed since the dialog was made
        if (Blocker is { } blocker)
        {
            return Refused(blocker);
        }

        if (Preview.NeedsConsent && !Consent)
        {
            return Refused("Nothing was moved: tick the box to confirm that you have read what will not be updated.");
        }

        if (SavesOpenScene && !SaveSceneConsent)
        {
            return Refused("Nothing was moved: the open scene has unsaved changes, and a move needs its file saved first (its undo history is cleared afterwards). Tick the box to save it, or cancel and keep editing.");
        }

        if (_project.Session.World.Assets is not { } assets)
        {
            return Refused("The game has no asset database.");
        }

        if (!_project.ImportGate.TryEnter())
        {
            return Refused("An import is running. Try again when it has ended.");
        }

        try
        {
            bool saved = false;
            if (SavesOpenScene)
            {
                if (!_project.TrySaveScene(out string? error))
                {
                    return Refused($"Nothing was moved: the open scene has unsaved changes and could not be saved first.\n{error}");
                }

                saved = true;
            }

            // What the scene's file holds now is what the editor's scene was made from (it was just saved, or has no changes): a later difference is somebody else's write or the move's own.
            string? sceneBefore = OpenSceneOf(_project);
            byte[]? sceneFile = sceneBefore is null ? null : ReadFile(assets.Files, sceneBefore);

            // The files and documents are looked at again, after the save (which may have added references) and after whatever happened while the dialog was open.
            MovePreview before = Preview;
            bool consent = Consent;
            Refresh();
            if (Preview.Fingerprint != before.Fingerprint)
            {
                string why = saved ? "The open scene was saved, and it or a change in the files" : "A change in the files";
                return new MoveResult(MoveOutcome.Changed, [], [], null, saved, false, $"Nothing was moved. {why} made the preview different: look at it again and confirm.");
            }

            Consent = consent;
            BeforeRun?.Invoke();
            return Run(assets, Preview, saved, sceneBefore, sceneFile);
        }
        finally
        {
            _project.ImportGate.Exit();
        }
    }

    private static MoveResult Refused(string message) => new(MoveOutcome.Refused, [], [], null, false, false, message);

    private sealed class RunState
    {
        public List<(string From, string To)> Moved { get; } = [];

        public List<string> NotMoved { get; } = [];

        public (string Path, string Message)? Failure { get; set; }

        public bool Reload { get; set; }

        public string? SceneNow { get; set; }

        public AssetUid SceneUid { get; set; }

        public List<string> Notes { get; } = [];
    }

    private MoveResult Run(AssetDatabase assets, MovePreview preview, bool saved, string? sceneBefore, byte[]? sceneFile)
    {
        var state = new RunState { SceneNow = sceneBefore, SceneUid = sceneBefore is null ? AssetUid.None : assets.UidOf(sceneBefore) };
        bool allowSkipped = preview.BlockingSkips.Count > 0;

        bool ok = RunStage(assets, preview, allowSkipped, state);
        if (ok && preview.CaseSteps.Count > 0)
        {
            // The files are under their temporary names; they go on to the names that were asked for.
            MovePreview second = Prepare(assets, [.. preview.CaseSteps.Select(s => (s.Temporary, s.Final))], _project.Session.DefFolders, _suffix, _project.GameFolder);
            if (!second.CanApply)
            {
                state.Failure = ("", second.Refused.Count > 0 ? second.Refused[0].Reason : "Nothing to move.");
                state.NotMoved.AddRange(preview.CaseSteps.Select(s => s.Temporary));
                ok = false;
            }
            else
            {
                ok = RunStage(assets, second, allowSkipped, state, recordMoves: false);
            }
        }

        AfterMove?.Invoke();
        List<(string From, string To)> moved = ok ? [.. state.Moved.Select(m => (m.From, Final(preview, m.To)))] : [.. state.Moved];
        _project.FollowGraphs(moved);
        if (moved.Count > 0 && !(KeepsHistory && preview.IsTrivial))
        {
            _project.FileHistory.Clear();   // its steps hold the old paths
        }

        string sceneMessage = FinishScene(assets.Files, sceneBefore, sceneFile, state, out bool reloaded);
        if (state.Moved.Count > 0)
        {
            _project.NotifyAssetsChanged();
        }

        string message = Describe(preview, moved, state, ok, saved, sceneMessage);
        if (ok)
        {
            Log.Info("Editor", message);
        }
        else
        {
            Log.Warn("Editor", message);
        }

        if (ok && moved.Count > 0)
        {
            // game.wgam names the entry scene and the icon by path, which a move does not rewrite: the manifest form is offered the new paths (it is the one place the editor can fix what the preview listed as "cannot rewrite").
            _project.OfferManifestMoves(moved);
        }

        MoveOutcome outcome = ok ? MoveOutcome.Moved : state.Moved.Count > 0 ? MoveOutcome.Partial : MoveOutcome.Failed;
        return new MoveResult(outcome, moved, state.NotMoved, state.Failure, saved, reloaded, message);
    }

    private static string Final(MovePreview preview, string path) =>
        preview.CaseSteps.Aggregate(path, (current, step) => current.Replace(VfsPath.FileName(step.Temporary), VfsPath.FileName(step.Final), StringComparison.Ordinal));

    private static byte[]? ReadFile(VirtualFileSystem files, string path)
    {
        try
        {
            return files.ReadAllBytes(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or VfsException or ArgumentException)
        {
            return null;
        }
    }

    // The files of one preview in one batch; false (with the failure noted) when it fails, in which case the content layer has put back what it moved.
    private bool RunStage(AssetDatabase assets, MovePreview preview, bool allowSkipped, RunState state, bool recordMoves = true)
    {
        List<(string From, string To)> pairs = [.. preview.Moves.Select(m => (m.From, m.To))];
        if (pairs.Count > 0)
        {
            MoveBatchReport report;
            try
            {
                report = assets.MoveMany(pairs, _project.Session.DefFolders, dryRun: false, allowSkipped);
            }
            catch (Exception e) when (e is ContentException or IOException or UnauthorizedAccessException or VfsException)
            {
                state.Failure = (pairs.Count == 1 ? pairs[0].From : "", e.Message);
                state.NotMoved.AddRange(pairs.Select(p => p.From));
                return false;
            }

            if (recordMoves)
            {
                state.Moved.AddRange(pairs);
            }

            foreach (string warning in report.Warnings.Where(w => !preview.Warnings.Contains(w)))
            {
                state.Notes.Add(warning);   // what only the real run found out (the import data could not be updated...)
            }

            if (state.SceneNow is { } scene)
            {
                // The scene was rewritten or names a file by UID alone: either way the paths it holds in memory are stale now.
                if (report.References.Changes.Any(c => c.Site.Document == scene) || report.References.Unchanged.Any(s => s.Document == scene && !(s.Value.Uid == state.SceneUid && !s.Value.HasPath)))
                {
                    state.Reload = true;
                }

                foreach ((string from, string to) in pairs)
                {
                    if (from == scene)
                    {
                        state.SceneNow = to;
                    }
                }
            }
        }

        CleanFolders(assets.Files, preview, state);
        return true;
    }

    // Folders that were asked for are made (an empty folder has no file to make it), and the old ones that are empty now are removed, the deepest first (a child is always longer than its parent). What is left in one stays.
    private static void CleanFolders(VirtualFileSystem files, MovePreview preview, RunState state)
    {
        try
        {
            foreach ((_, string to) in preview.Folders.OrderBy(f => f.To.Length))
            {
                if (!files.DirectoryExists(to))
                {
                    files.CreateDirectory(to);
                }
            }

            foreach ((string from, _) in preview.Folders.OrderByDescending(f => f.From.Length))
            {
                if (!files.DirectoryExists(from))
                {
                    continue;
                }

                if (files.EnumerateFiles(from).Count == 0 && files.EnumerateDirectories(from).Count == 0)
                {
                    files.Delete(from);
                }
                else
                {
                    state.Notes.Add($"{from} still holds files that did not move (hidden or settings files): it was left in place.");
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or VfsException or ArgumentException)
        {
            state.Notes.Add($"The folders could not be tidied up ({e.Message}).");
        }
    }

    // The open scene after the files moved: read again from its file when its references went stale or the file is not what it was (whatever the outcome), its path follows its own move, and the undo
    // history, whose commands hold the old paths, is cleared after any move.
    private string FinishScene(VirtualFileSystem files, string? sceneBefore, byte[]? sceneFile, RunState state, out bool reloaded)
    {
        reloaded = false;
        if (sceneBefore is null || state.SceneNow is not { } sceneNow)
        {
            return "";
        }

        byte[]? now = ReadFile(files, sceneNow);
        bool fileChanged = sceneFile is null || now is null || !now.AsSpan().SequenceEqual(sceneFile);
        if (!state.Reload && !fileChanged)
        {
            if (state.Moved.Count == 0)
            {
                return "";
            }

            if (sceneNow != sceneBefore && _project.ScenePath is { } current && VfsPath.TryParse(current, out string canonical, out _) && canonical == sceneBefore)
            {
                _project.FollowScene(sceneNow);
            }

            if (KeepsHistory && Preview.IsTrivial)
            {
                return "";
            }

            _project.History.Clear();   // its commands hold handles of the old paths: undoing one would write a path that is gone
            return "\nThe open scene's undo history was cleared.";
        }

        List<string[]?> selected = [.. _project.Selected.Items.Select(e => NamePath(_project.World, e))];
        string[]? active = _project.Selected.Active is { } a ? NamePath(_project.World, a) : null;
        string? error = null;
        bool opened = false;
        try
        {
            opened = _project.TryOpenScene(sceneNow, out error);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            error = e.Message;   // a component or a loader that fails in its own way
        }

        if (!opened)
        {
            // What is in memory names the old paths, and the next Save would write them over the rewritten file: the scene is closed. It was saved before the move when it had changes, so its content is in the file.
            try
            {
                _project.NewScene();
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                Log.Error("Editor", $"The scene could not be closed: {e.Message}");
            }

            return $"\nThe scene {sceneNow} could not be read again ({error}). It was closed (its selection and undo history are gone, its content is in its file): open it from the browser once it can be read.";
        }

        reloaded = true;
        World world = _project.World;
        List<Entity> found = [.. selected.Where(path => path is not null).Select(path => Find(world, path!)).Where(e => e is not null).Select(e => e!.Value)];
        if (found.Count > 0)
        {
            Entity? activeEntity = active is null ? null : Find(world, active);
            _project.Selected.Set(found, activeEntity is { } entity && found.Contains(entity) ? entity : found[^1]);
        }

        return "\nThe open scene was read again from its file (its undo history was cleared).";
    }

    // The names from the root to the entity, or null when two siblings share a name on the way (the entity cannot be found again by names).
    private static string[]? NamePath(World world, Entity entity)
    {
        var names = new List<string>();
        for (Entity current = entity; !current.IsNull; current = world.GetParent(current))
        {
            string name = world.GetName(current) ?? "";
            IEnumerable<Entity> siblings = world.GetParent(current).IsNull ? world.Roots() : world.Children(world.GetParent(current));
            if (siblings.Count(s => (world.GetName(s) ?? "") == name) != 1)
            {
                return null;
            }

            names.Add(name);
        }

        names.Reverse();
        return [.. names];
    }

    private static Entity? Find(World world, string[] path)
    {
        IEnumerable<Entity> level = world.Roots();
        Entity? found = null;
        foreach (string name in path)
        {
            List<Entity> matches = [.. level.Where(e => world.GetName(e) == name)];
            if (matches.Count != 1)
            {
                return null;
            }

            found = matches[0];
            level = world.Children(matches[0]);
        }

        return found;
    }

    private static string Describe(MovePreview preview, List<(string From, string To)> moved, RunState state, bool ok, bool saved, string sceneMessage)
    {
        string notes = state.Notes.Count == 0 ? "" : "\n" + string.Join('\n', state.Notes.Distinct(StringComparer.Ordinal));
        string savedNote = saved ? "\nThe open scene was saved first." : "";
        if (ok)
        {
            string what = preview.Requested.Count == 1 ? $"{VfsPath.FileName(preview.Requested[0].From)} to {preview.Requested[0].To}" : Plural.Of(preview.Requested.Count, "item");
            int rewritten = preview.Changes.Select(c => c.Document).Distinct(StringComparer.Ordinal).Count();
            string refs = preview.Changes.Count == 0 ? "" : $", {Plural.Of(preview.Changes.Count, "reference")} in {Plural.Of(rewritten, "document")} rewritten";
            return $"Moved {what}{refs}.{savedNote}{notes}{sceneMessage}";
        }

        string at = state.Failure is { } failure ? $"\n{(failure.Path.Length > 0 ? failure.Path + ": " : "")}{failure.Message}" : "";
        if (moved.Count == 0)
        {
            return $"Nothing moved.{at}{savedNote}{notes}{sceneMessage}";
        }

        // Only a rename that changes case gets here: the first step is done and the second failed.
        string stranded = string.Join(", ", preview.CaseSteps.Select(s => s.Temporary));
        return $"The first step of the rename is done and the second failed: {stranded} has a temporary name (it is still a file of its kind, and what names it says so). Rename it to the name you wanted.{at}{savedNote}{notes}{sceneMessage}";
    }

    /// <summary>The open scene's file as a canonical virtual path (a scene opened by its UID is found through the database), or null for a scene with no file.</summary>
    internal static string? OpenSceneOf(EditorProject project)
    {
        if (project.ScenePath is not { } scene)
        {
            return null;
        }

        try
        {
            string resolved = project.Session.World.Assets?.ResolvePath(scene) ?? scene;
            return VfsPath.TryParse(resolved, out string canonical, out _) ? canonical : resolved;
        }
        catch (ContentException)
        {
            return scene;
        }
    }
}
