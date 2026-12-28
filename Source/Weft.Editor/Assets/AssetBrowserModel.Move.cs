using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Core.Logging;

namespace Weft.Editor.Assets;

public sealed partial class AssetBrowserModel
{
    /// <summary>The move or rename that waits for an answer: what it would do (<see cref="MoveDialogModel.Preview"/>) and the person's consent. Null when none waits.</summary>
    public MoveDialogModel? PendingMove { get; private set; }

    /// <summary>Why files cannot be renamed or moved now (the game plays, an import runs, there is no file system), or null.</summary>
    public string? MoveBlocker =>
        _project.IsPlaying ? "Stop the game first: its files are open while it runs."
        : _project.ImportBusy ? "An import is running. Try again when it has ended."
        : Files is null ? "The game has no file system." : null;

    // The only thing in the way is an import, which ends by itself: a name can be typed meanwhile, and the file gets it afterwards.
    private bool OnlyImporting => !_project.IsPlaying && _project.ImportBusy && Files is not null;

    private readonly Queue<(string From, string To, bool Fresh)> _renames = [];

    /// <summary>The renames that were asked for while an import ran, which are made when it has ended.</summary>
    public int WaitingRenames => _renames.Count;

    // Makes the renames that waited for an import, one after the other: one that needs an answer has its dialog first.
    private void MakeWaitingRenames()
    {
        while (_renames.Count > 0 && PendingMove is null && MoveBlocker is null)
        {
            (string from, string to, bool fresh) = _renames.Dequeue();
            if (Files!.Exists(from))
            {
                Notice = "";
                _ = BeginMove([(from, to)], fresh);
            }
            else
            {
                Notice = $"{VfsPath.FileName(from)} is not there any more.";
            }
        }
    }

    /// <summary>
    /// Asks for the new name of the file or folder at <paramref name="path"/> (F2, a slow click): a prompt with the current name. False, with <see cref="Notice"/>, for what cannot be renamed: a sub-asset (it follows
    /// its model), the import cache, a root, something read-only, or while the game plays.
    /// </summary>
    public bool BeginRename(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!OnlyImporting && MoveBlocker is { } blocker)
        {
            Notice = blocker;
            return false;
        }

        if (Files is not { } files || !files.Exists(path))
        {
            Notice = "It is not there any more.";
            return false;
        }

        if (OwnerOf(path) is { } owner)
        {
            Notice = $"{VfsPath.FileName(path)} was made from {VfsPath.FileName(owner)} by the import: it is renamed with that asset.";
            return false;
        }

        if (IsInCache(path) || IsRoot(path))
        {
            Notice = "The import cache and the roots of the game's files cannot be renamed.";
            return false;
        }

        if (!CanWriteAt(path))
        {
            Notice = $"{VfsPath.FileName(path)}: {ReadOnlyReason(path)}";
            return false;
        }

        string folder = VfsPath.DirectoryOf(path);
        string name = VfsPath.FileName(path);
        bool isFolder = files.DirectoryExists(path);
        string extension = isFolder ? "" : Path.GetExtension(name);
        // The text is the name without its extension (the person edits what they mean to), which a checkbox of the dialog can unlock.
        Prompt = new NamePrompt(PromptKind.Rename, isFolder ? "Rename folder" : "Rename file", name[..^extension.Length], extension, folder, newName => RenameProblem(path, newName), source: path);
        return true;
    }

    /// <summary>What is wrong with <paramref name="name"/> as the new name of <paramref name="path"/>, or null. A name that only changes the case is fine; a sibling that a file system which ignores case or accents would take for the same name is not.</summary>
    public string? RenameProblem(string path, string name)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(name);
        name = name.Trim();
        if (name.Length > 0 && name == VfsPath.FileName(path))
        {
            return "That is already its name.";
        }

        if (NameProblem(name) is { } syntax)
        {
            return syntax;
        }

        if (Files is not { } files)
        {
            return null;
        }

        string folder = VfsPath.DirectoryOf(path);
        if (AssetNames.SiblingClash(files, folder, name, except: path) is { } listed)
        {
            return AssetNames.ClashMessage(name, listed, folder);
        }

        string target = VfsPath.Combine(folder, name);
        return !string.Equals(path, target, StringComparison.OrdinalIgnoreCase) && (files.Exists(target) || files.FileExists(target + ImportSidecar.Suffix))
            ? AssetNames.ClashMessage(name, name, folder)
            : null;
    }

    /// <summary>Goes on from the rename prompt: makes the move of the file to its new name (see <see cref="BeginMove"/>), or has it wait for an import that runs. False when the name is wrong (<see cref="Notice"/> says why and the prompt stays) or nothing was asked.</summary>
    public bool AcceptRename()
    {
        if (Prompt is not { Kind: PromptKind.Rename, Source: { } source } prompt)
        {
            return false;
        }

        if (prompt.Problem is { } problem)
        {
            Notice = problem;
            return false;
        }

        Prompt = null;
        string target = VfsPath.Combine(VfsPath.DirectoryOf(source), prompt.FileName);
        if (OnlyImporting)
        {
            _renames.Enqueue((source, target, prompt.Fresh));
            Notice = $"{VfsPath.FileName(source)} is renamed when the import has ended.";
            return true;
        }

        return BeginMove([(source, target)], prompt.Fresh);
    }

    /// <summary>
    /// Asks to move <paramref name="paths"/> into the folder <paramref name="folder"/> (a drop on a folder), each keeping its name. See <see cref="BeginMove"/>. False, with <see cref="Notice"/>, when that is not a folder.
    /// </summary>
    public bool BeginMoveInto(IReadOnlyList<string> paths, string folder)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(folder);
        if (Files is not { } files || !VfsPath.TryParse(folder, out string canonical, out _) || (canonical != "res://" && !files.DirectoryExists(canonical)))
        {
            Notice = "That is not a folder of the game.";
            return false;
        }

        // What is dropped on the folder it is already in, or a folder on itself, goes nowhere: that is not worth a dialog.
        List<(string From, string To)> moves = [.. TopLevelOf(paths).Select(p => (p, VfsPath.Combine(canonical, VfsPath.FileName(p.TrimEnd('/'))))).Where(m => m.Item1 != m.Item2 && m.Item1 != canonical)];
        return moves.Count > 0 && BeginMove(moves);
    }

    /// <summary>
    /// Works out what moving <paramref name="moves"/> (a path and the path it should have, files or folders) would do and keeps it as <see cref="PendingMove"/> for the dialog. When nothing but the files themselves
    /// moves (no reference to rewrite or to go stale, nothing to warn about, no unsaved scene to save) it is done at once and the dialog is skipped. False, with <see cref="Notice"/>, when nothing was asked, the game plays
    /// or an import runs; a move that is refused is still shown by the dialog, with the reasons. <paramref name="fresh"/>: the file was made a moment ago and gets its first name (see <see cref="MoveDialogModel.KeepsHistory"/>).
    /// </summary>
    public bool BeginMove(IReadOnlyList<(string From, string To)> moves, bool fresh = false)
    {
        ArgumentNullException.ThrowIfNull(moves);
        if (moves.Count == 0)
        {
            return false;
        }

        if (MoveBlocker is { } blocker)
        {
            Notice = blocker;
            return false;
        }

        // What is seen through a package's mod:// folder is moved through the same file under res:// (see WritableAlias).
        moves = [.. moves.Select(m => (ResolveWritable(m.From), ResolveWritable(m.To)))];
        var dialog = new MoveDialogModel(_project, moves) { KeepsHistory = fresh };
        // A single file that nothing names and the open scene does not care about is done at once. A folder, several items, a file something names, and a scene that has to be saved first always ask: a move cannot be undone.
        bool single = moves.Count == 1 && Files is { } files && files.FileExists(moves[0].From);
        if (single && !dialog.SavesOpenScene && dialog.Preview is { IsTrivial: true } && !dialog.ReloadsOpenScene)
        {
            _ = Moved(dialog.Apply(), dialog);
            return true;
        }

        PendingMove = dialog;
        return true;
    }

    /// <summary>Closes the move dialog and moves nothing.</summary>
    public void CancelMove() => PendingMove = null;

    /// <summary>
    /// Carries out <see cref="PendingMove"/> (see <see cref="MoveDialogModel.Apply"/>). The dialog closes, except when the answer is "the files changed, look again": it then shows the new preview. <see cref="Notice"/>
    /// says what happened. Null when nothing waits.
    /// </summary>
    public MoveResult? ConfirmMove()
    {
        if (PendingMove is not { } dialog)
        {
            return null;
        }

        MoveResult result = dialog.Apply();
        if (result.Outcome != MoveOutcome.Changed)
        {
            PendingMove = null;
        }

        return Moved(result, dialog);
    }

    // What the browser does after a move: says what happened, looks at the files again, and selects what moved when it is in the folder shown.
    private MoveResult Moved(MoveResult result, MoveDialogModel dialog)
    {
        Notice = result.Message.Split('\n')[0];
        if (result.Outcome == MoveOutcome.Changed)
        {
            PendingMove = dialog;   // what it would do is not what was agreed to: the dialog shows the new preview
        }

        if (result.Outcome != MoveOutcome.Moved)
        {
            Log.Warn("Editor", result.Message);
        }

        if (result.Moved.Count > 0)
        {
            Invalidate();
            Refresh();
            IEnumerable<string> moved = dialog.Requested.Select(r => r.To).Concat(result.Moved.Select(m => m.To));
            Select(moved.Concat(moved.Select(ViewAlias).OfType<string>()));
            if (Selected.Count > 0)
            {
                _reveal = Selected[0];
            }
        }

        return result;
    }
}
