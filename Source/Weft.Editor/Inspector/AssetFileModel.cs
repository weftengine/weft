using System;
using System.IO;
using Weft.Content;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Editor.Editing;

namespace Weft.Editor.Inspector;

/// <summary>
/// What the inspector models of a single asset file (<see cref="MaterialInspectorModel"/>, <see cref="PhysicsMaterialInspectorModel"/>) share: the file's path and the rule that only files of the game folder are edited,
/// the problems to show, and when an edit is written. An edit changes the document in memory at once, so the inspector shows it; the file is written when the edit is <i>committed</i>: right away for a setter called
/// on its own (a toggle, a pick), or at the end of a gesture for a drag, which runs its setters inside <see cref="Preview"/> and calls <see cref="Commit"/> when the button is let go. A drag so writes the file
/// (and reloads what uses it) once, not on every frame. Every write is a step of <see cref="EditorProject.FileHistory"/>, which Undo takes back.
/// <para>
/// The file can change under the model (another program, version control, a move that rewrites references). It is read again when that is seen (<see cref="Update"/>, and before an edit is applied), so an edit always goes on top
/// of what the file says; a change that comes while a drag is going on wins over the drag, which is then not written.
/// </para>
/// </summary>
public abstract class AssetFileModel
{
    private readonly DiskCopy _disk = new();
    private int _previewing;
    private int _seenVersion;

    /// <summary>Creates a model for the file at <paramref name="path"/> of <paramref name="project"/>; the subclass calls <see cref="Reload"/>.</summary>
    protected AssetFileModel(EditorProject project, string path)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(path);
        Project = project;
        Path = VfsPath.Normalize(path);
        ReadOnly = IsReadOnlyPath(Path);
    }

    /// <summary>The project the file belongs to. Its session is replaced by Play and Stop, so what comes from it is asked for each time.</summary>
    protected EditorProject Project { get; }

    /// <summary>The project's database of UIDs, or null when it has none.</summary>
    protected AssetDatabase? Assets => Project.Session.World.Assets;

    private VirtualFileSystem Files => Project.Session.World.Files ?? throw new InvalidOperationException("The project has no virtual file system.");

    /// <summary>Normalized virtual path of the file.</summary>
    public string Path { get; }

    /// <summary>True when the file is in a read-only source (a package or mod): only files of the game folder (<c>res://</c>) are edited.</summary>
    public bool ReadOnly { get; }

    /// <summary>Error message if the file could not be loaded or resolved; null when valid.</summary>
    public string? LoadProblem { get; private set; }

    /// <summary>Error message if the last edit was rejected or could not be written; null when clean.</summary>
    public string? SaveProblem { get; protected set; }

    /// <summary>True when an edit is not in the file yet, because it was made in <see cref="Preview"/> or could not be written: <see cref="Commit"/> writes it.</summary>
    public bool HasPendingEdit { get; private set; }

    /// <summary>True when the file at <paramref name="path"/> (a normalized virtual path) may not be edited: it is not in the game folder.</summary>
    public static bool IsReadOnlyPath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return !path.StartsWith("res://", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Reads the file again and resolves its parent chain; a pending edit is dropped.</summary>
    public void Reload()
    {
        LoadProblem = null;
        SaveProblem = null;
        HasPendingEdit = false;
        _seenVersion = Project.AssetsVersion;
        _disk.Read(Files, Path);
        try
        {
            Read(Files, Assets ?? throw new ContentException("The project has no asset database."));
        }
        catch (Exception e) when (e is ContentException or IOException or VfsException or UnauthorizedAccessException)
        {
            Forget();
            LoadProblem = e.Message;
        }
    }

    /// <summary>Follows the files of the project: when some have changed, the document and its parents are read again, unless an edit is pending. Call it every frame the model is shown.</summary>
    public void Update()
    {
        if (_seenVersion == Project.AssetsVersion || HasPendingEdit)
        {
            return;
        }

        string? problem = _disk.IsStale(Files, Path) ? null : SaveProblem;
        Reload();
        SaveProblem = problem;      // it is about the last edit, which another file's change does not take back
    }

    /// <summary>Runs <paramref name="edit"/> (calls of the setters) with the writes held back: the document changes in memory, and <see cref="Commit"/> writes the file when the gesture is over.</summary>
    public void Preview(Action edit)
    {
        ArgumentNullException.ThrowIfNull(edit);
        _previewing++;
        try
        {
            edit();
        }
        finally
        {
            _previewing--;
        }
    }

    /// <summary>Writes what <see cref="Preview"/> changed to the file; does nothing when no edit is pending.</summary>
    public void Commit()
    {
        if (HasPendingEdit)
        {
            Write();
        }
    }

    /// <summary>Reads the document from its file and resolves it; throws when either fails.</summary>
    protected abstract void Read(VirtualFileSystem files, AssetDatabase assets);

    /// <summary>Drops the document: it could not be read.</summary>
    protected abstract void Forget();

    /// <summary>The whole text of the file for the document as it is now.</summary>
    protected abstract string ToText();

    /// <summary>Called when the file was written: tells what uses it.</summary>
    protected virtual void OnWritten()
    {
    }

    /// <summary>Whether an edit can be made now. A file that changed since it was read is read again first, so that the edit goes on top of what it says.</summary>
    protected bool CanEdit()
    {
        if (ReadOnly || Assets is null)
        {
            return false;
        }

        if (!HasPendingEdit && _disk.IsStale(Files, Path))
        {
            Reload();
        }

        SaveProblem = null;
        return LoadProblem is null;
    }

    /// <summary>Called when an edit changed the document in memory: writes now, or leaves it pending inside <see cref="Preview"/>.</summary>
    protected void EditApplied()
    {
        HasPendingEdit = true;
        if (_previewing == 0)
        {
            Write();
        }
    }

    // Writes the document to its file, as an undo step, and tells what uses it. SaveProblem says why when that fails; the edit is still pending then, so that the next Commit tries again.
    private void Write()
    {
        if (_disk.IsStale(Files, Path))
        {
            Reload();
            SaveProblem = $"{VfsPath.FileName(Path)} changed on disk while it was being edited: it was read again, and the edit was not written.";
            return;
        }

        try
        {
            ReadOnlyMemory<byte>? before = _disk.Contents;
            _disk.Write(Files, Path, ToText());
            HasPendingEdit = false;
            if (before is { } old && _disk.Contents is { } now && !old.Span.SequenceEqual(now.Span))
            {
                Project.FileHistory.Execute(new AssetFileCommand(Project, Path, old, now));
                Project.FileHistory.Seal();
            }

            OnWritten();
        }
        catch (Exception e) when (e is ContentException or IOException or VfsException or UnauthorizedAccessException)
        {
            SaveProblem = e.Message;
        }
    }
}
