using System;
using System.Collections.Generic;
using System.Linq;

namespace Weft.Editor.Editing;

/// <summary>Something open in the editor that has changes its file does not have.</summary>
/// <param name="Name">What to call it in a question (<c>the scene res://scenes/level.wscn</c>).</param>
/// <param name="Save">Writes it. Not saved with no error means that it has no file yet and the user has to say where.</param>
/// <param name="CanSave">False when its file cannot be written: the changes can only be dropped.</param>
public sealed record UnsavedDocument(string Name, Func<(bool Saved, string? Error)> Save, bool CanSave = true);

/// <summary>
/// The one question before the editor leaves something behind (quit, another project, another scene, another graph): what is not saved, and whether to save it. Whatever closes documents asks here, with the documents it
/// closes, and goes on when nothing is lost. No ImGui here: the editor draws the question while <see cref="IsAsking"/>.
/// </summary>
/// <param name="tell">Shows a message the user must read (a file that could not be written).</param>
/// <param name="saveSceneAs">Asks where to save a scene that has no file yet, and calls back once it is saved there.</param>
public sealed class LeaveGate(Action<string> tell, Action<Action> saveSceneAs)
{
    private Action? _go;
    private bool _open;

    /// <summary>What the user is about to do (<c>Quit</c>, <c>Open another project</c>).</summary>
    public string What { get; private set; } = "";

    /// <summary>The documents that would lose their changes.</summary>
    public IReadOnlyList<UnsavedDocument> Unsaved { get; private set; } = [];

    /// <summary>A question waits for an answer.</summary>
    public bool IsAsking => _go is not null;

    /// <summary>Every document can be saved: saving is one of the answers.</summary>
    public bool CanSave => Unsaved.All(static d => d.CanSave);

    /// <summary>Does <paramref name="go"/> now when nothing is unsaved, else once the question is answered with <see cref="Save"/> or <see cref="Discard"/>. A question that waits is replaced.</summary>
    public void Ask(string what, IReadOnlyList<UnsavedDocument> unsaved, Action go)
    {
        ArgumentNullException.ThrowIfNull(unsaved);
        ArgumentNullException.ThrowIfNull(go);
        Cancel();
        if (unsaved.Count == 0)
        {
            go();
            return;
        }

        What = what;
        Unsaved = unsaved;
        _go = go;
        _open = true;
    }

    /// <summary>True once for each question: the popup is to be opened.</summary>
    public bool TakeOpen()
    {
        bool open = _open;
        _open = false;
        return open;
    }

    /// <summary>Saves the documents and goes on. When one is not saved nothing is left behind: the message says why, or the user is asked where to save the scene first.</summary>
    public void Save()
    {
        if (_go is not { } go)
        {
            return;
        }

        IReadOnlyList<UnsavedDocument> unsaved = Unsaved;
        Cancel();
        SaveThenGo(unsaved, go);
    }

    /// <summary>Goes on without saving.</summary>
    public void Discard()
    {
        Action? go = _go;
        Cancel();
        go?.Invoke();
    }

    /// <summary>Stays: nothing is saved and nothing is left.</summary>
    public void Cancel()
    {
        _go = null;
        _open = false;
        Unsaved = [];
    }

    private void SaveThenGo(IReadOnlyList<UnsavedDocument> unsaved, Action go)
    {
        for (int i = 0; i < unsaved.Count; i++)
        {
            (bool saved, string? error) = unsaved[i].Save();
            if (saved)
            {
                continue;
            }

            if (error is not null)
            {
                tell(error);
            }
            else
            {
                List<UnsavedDocument> rest = [.. unsaved.Skip(i + 1)];
                saveSceneAs(() => SaveThenGo(rest, go));
            }

            return;
        }

        go();
    }
}
