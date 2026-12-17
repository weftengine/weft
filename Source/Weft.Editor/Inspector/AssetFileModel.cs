using System;
using Weft.Content.FileSystem;

namespace Weft.Editor.Inspector;

/// <summary>
/// What the inspector models of a single asset file (<see cref="MaterialInspectorModel"/>, <see cref="PhysicsMaterialInspectorModel"/>) share: the file's path and the rule that only files of the game folder are edited,
/// the problems to show, and when an edit is written. An edit changes the document in memory at once, so the inspector shows it; the file is written when the edit is <i>committed</i>: right away for a setter called
/// on its own (a toggle, a pick), or at the end of a gesture for a drag, which runs its setters inside <see cref="Preview"/> and calls <see cref="Commit"/> when the button is let go. A drag so writes the file
/// (and reloads what uses it) once, not on every frame.
/// </summary>
public abstract class AssetFileModel
{
    private int _previewing;

    /// <summary>Creates a model for the file at <paramref name="path"/>.</summary>
    protected AssetFileModel(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        Path = VfsPath.Normalize(path);
        ReadOnly = IsReadOnlyPath(Path);
    }

    /// <summary>Normalized virtual path of the file.</summary>
    public string Path { get; }

    /// <summary>True when the file is in a read-only source (a package or mod): only files of the game folder (<c>res://</c>) are edited.</summary>
    public bool ReadOnly { get; }

    /// <summary>Error message if the file could not be loaded or resolved; null when valid.</summary>
    public string? LoadProblem { get; protected set; }

    /// <summary>Error message if the last edit was rejected or could not be written; null when clean.</summary>
    public string? SaveProblem { get; protected set; }

    /// <summary>True when an edit made in <see cref="Preview"/> is not in the file yet: <see cref="Commit"/> writes it.</summary>
    public bool HasPendingEdit { get; private set; }

    /// <summary>True when the file at <paramref name="path"/> (a normalized virtual path) may not be edited: it is not in the game folder.</summary>
    public static bool IsReadOnlyPath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return !path.StartsWith("res://", StringComparison.OrdinalIgnoreCase);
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
        if (!HasPendingEdit)
        {
            return;
        }

        HasPendingEdit = false;
        Write();
    }

    /// <summary>Writes the document to its file (and tells what uses it); sets <see cref="SaveProblem"/> when that fails.</summary>
    protected abstract void Write();

    /// <summary>Called when an edit changed the document in memory: writes now, or leaves it pending inside <see cref="Preview"/>.</summary>
    protected void EditApplied()
    {
        if (_previewing > 0)
        {
            HasPendingEdit = true;
        }
        else
        {
            HasPendingEdit = false;
            Write();
        }
    }

    /// <summary>Forgets a pending edit: the document was read again from the file.</summary>
    protected void DiscardPendingEdit() => HasPendingEdit = false;
}
