using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Weft.Content;
using Weft.Content.Assets;
using Weft.Core.Logging;
using Weft.Editor.Editing;
using Weft.Editor.Graphs;

namespace Weft.Editor.Recovery;

/// <summary>A copy that an editor left behind, as the person is asked about it.</summary>
/// <param name="Name">What to call the document (<c>the scene res://scenes/level.wscn</c>).</param>
/// <param name="Time">When the copy was made.</param>
/// <param name="FileIsNewer">The document's file was written after the copy was made.</param>
public sealed record RecoveryOffer(string Name, DateTimeOffset Time, bool FileIsNewer)
{
    internal RecoverySession Session { get; init; } = null!;

    internal RecoveryCopy Copy { get; init; } = null!;
}

/// <summary>
/// Keeps copies of the open project's unsaved work in the editor's folder, and offers the ones that an editor that did not close left behind. A copy is made every few minutes and before Play, of the scene, the
/// prefabs and the graphs that have changes; it is removed as soon as its document has none (saved, undone, or dropped). The game's files are never written and the unsaved mark is never cleared.
/// <see cref="Update"/> is called every frame. <see cref="End"/> is for a project that is closed on purpose; <see cref="IDisposable.Dispose"/> alone leaves the copies, as a crash does.
/// </summary>
public sealed class Autosave : IDisposable
{
    // A document with unsaved changes. Key says which document it is; Token, Revision and Path say which state of it.
    private sealed record Document(object Key, RecoveryKind Kind, string? Path, object Token, long Revision, Func<string> Text);

    private sealed record Written(Document State, RecoveryCopy Copy);

    private readonly EditorProject _project;
    private readonly RecoveryStore _store;
    private readonly TimeProvider _clock;
    private readonly Func<double> _minutes;
    private readonly List<RecoverySession> _left;
    private readonly Dictionary<object, Written> _written = [];
    private readonly Dictionary<object, RecoveryOffer> _recovered = [];   // brought back, and kept until this run has a copy of its own or the document is saved
    private RecoverySession? _own;
    private long? _since;
    private bool _warned;

    /// <summary>Starts keeping copies of <paramref name="project"/>'s work, and looks for what was left of it.</summary>
    /// <param name="project">The open project.</param>
    /// <param name="recoveryFolder">The <c>recovery</c> folder of the editor.</param>
    /// <param name="clock">What the interval is counted on, and the copies are dated by.</param>
    /// <param name="minutes">Every how many minutes a copy is made, read each time; 0 is never.</param>
    public Autosave(EditorProject project, string recoveryFolder, TimeProvider clock, Func<double> minutes)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(minutes);
        _project = project;
        _clock = clock;
        _minutes = minutes;
        _store = new RecoveryStore(recoveryFolder, project.GameFolder);
        _left = _store.TakeLeftBehind();
        Offers = [.. _left.SelectMany(session => session.Copies.Select(copy => Offer(session, copy))).OrderByDescending(static o => o.Time)];
        project.BeforePlay += BeforePlay;
    }

    /// <summary>What was left behind and not answered yet, the latest first. Answered with <see cref="Recover"/>, <see cref="Discard"/> or <see cref="NotNow"/>.</summary>
    public IReadOnlyList<RecoveryOffer> Offers { get; private set; }

    /// <summary>Removes the copies of what has no unsaved changes any more, and makes the copies that are due.</summary>
    public void Update()
    {
        List<Document> unsaved = Unsaved();
        Forget(unsaved);
        if (unsaved.Count == 0)
        {
            _since = null;
            return;
        }

        _since ??= _clock.GetTimestamp();
        double minutes = _minutes();
        if (minutes > 0 && _clock.GetElapsedTime(_since.Value) >= TimeSpan.FromMinutes(minutes))
        {
            Write(unsaved);
        }
    }

    /// <summary>
    /// Opens what <see cref="Offers"/> lists, not saved, and keeps it. A copy that does not open, or has no place (two copies of the scene), stays where it is for the next time.
    /// </summary>
    /// <param name="openGraph">Opens the graph editor on a path and returns its model, or null when that editor holds unsaved changes.</param>
    /// <returns>A line for each copy that was not recovered, with the reason.</returns>
    public IReadOnlyList<string> Recover(Func<string, GraphEditorModel?> openGraph)
    {
        ArgumentNullException.ThrowIfNull(openGraph);
        var problems = new List<string>();

        // The scene first: opening it closes the prefabs.
        foreach (RecoveryOffer offer in Offers.OrderBy(static o => o.Copy.Kind))
        {
            string? error;
            try
            {
                error = Open(offer, offer.Session.Text(offer.Copy), openGraph);
            }
            catch (Exception e) when (IsProblem(e))
            {
                error = e.Message;
            }

            if (error is not null)
            {
                problems.Add($"{offer.Name}: {error}");
                Log.Warn("Editor", $"Not recovered: {offer.Name}: {error} The copy is {Path.Combine(offer.Session.Folder, offer.Copy.File)}.");
            }
        }

        Offers = [];
        if (_minutes() > 0)
        {
            Write(Unsaved());   // a copy of this run at once, after which the old one goes
        }

        return problems;
    }

    /// <summary>Deletes what <see cref="Offers"/> lists.</summary>
    public void Discard()
    {
        foreach (RecoveryOffer offer in Offers)
        {
            offer.Session.Remove(offer.Copy);
        }

        Offers = [];
        LetGo();
    }

    /// <summary>Leaves what <see cref="Offers"/> lists, to be asked about the next time.</summary>
    public void NotNow()
    {
        Offers = [];
        LetGo();
    }

    /// <summary>The project is closed on purpose: what was not saved was dropped, and this run's copies go. What was not answered or not recovered stays.</summary>
    public void End()
    {
        Forget([]);
        Dispose();
    }

    /// <summary>Stops, leaving the copies where they are.</summary>
    public void Dispose()
    {
        _project.BeforePlay -= BeforePlay;
        if (_own is { Copies.Count: 0 } && Directory.Exists(_own.Folder))
        {
            _own.Delete();   // nothing could be written into it
        }

        _own?.Dispose();
        _own = null;
        LetGo();
        _written.Clear();
        _recovered.Clear();
        Offers = [];
    }

    private void LetGo()
    {
        foreach (RecoverySession session in _left)
        {
            session.Dispose();
        }

        _left.Clear();
    }

    private void BeforePlay()
    {
        if (_minutes() > 0)
        {
            Write(Unsaved());
        }
    }

    private List<Document> Unsaved()
    {
        var unsaved = new List<Document>();
        if (_project.SceneDirty)
        {
            // While the game plays the world is the game's: the copy made before Play holds what is edited.
            unsaved.Add(new Document("scene", RecoveryKind.Scene, _project.ScenePath, _project.SceneHistory, _project.SceneHistory.Revision, () => _project.SceneWorld.SaveScene()));
        }

        foreach (PrefabStageEntry stage in _project.PrefabStages)
        {
            if (stage.Dirty)
            {
                unsaved.Add(new Document("prefab " + stage.Path, RecoveryKind.Prefab, stage.Path, stage, stage.History.Revision, stage.Stage.ContentsText));
            }
        }

        foreach (GraphEditorModel graph in _project.Graphs)
        {
            if (graph.Dirty)
            {
                // Every edit makes another document, and an undo brings back an earlier one.
                unsaved.Add(new Document(graph, RecoveryKind.Graph, graph.Path, graph.Root, 0, () => graph.Root.ToXml()));
            }
        }

        return unsaved;
    }

    // What is not among the unsaved documents needs no copy.
    private void Forget(List<Document> unsaved)
    {
        if (_written.Count == 0 && _recovered.Count == 0)
        {
            return;
        }

        foreach (object key in _written.Keys.Concat(_recovered.Keys).Where(key => !unsaved.Exists(d => d.Key.Equals(key))).Distinct().ToList())
        {
            if (_written.Remove(key, out Written? written))
            {
                _own!.Remove(written.Copy);
            }

            RemoveRecovered(key);
        }

        if (_own is { Copies.Count: 0 })
        {
            _own.Dispose();
            _own = null;    // its folder went with its last copy
        }
    }

    private void RemoveRecovered(object key)
    {
        if (_recovered.Remove(key, out RecoveryOffer? old))
        {
            old.Session.Remove(old.Copy);
        }
    }

    private void Write(List<Document> unsaved)
    {
        _since = _clock.GetTimestamp();
        foreach (Document document in unsaved)
        {
            if (document.Kind == RecoveryKind.Scene && _project.IsPlaying)
            {
                continue;
            }

            Written? before = _written.GetValueOrDefault(document.Key);
            if (before is not null && ReferenceEquals(before.State.Token, document.Token) && before.State.Revision == document.Revision && before.State.Path == document.Path)
            {
                continue;
            }

            try
            {
                string extension = document.Kind switch
                {
                    RecoveryKind.Scene => AssetFormats.Scene.Extension,
                    RecoveryKind.Prefab => AssetFormats.Prefab.Extension,
                    _ => Path.GetExtension(document.Path!),
                };
                string text = document.Text();
                DateTimeOffset now = _clock.GetUtcNow();
                _own ??= _store.NewSession(now);
                _written[document.Key] = new Written(document, _own.Put(document.Kind, document.Path, extension, text, now, before?.Copy));
                RemoveRecovered(document.Key);
            }
            catch (Exception e) when (IsProblem(e))
            {
                if (!_warned)
                {
                    _warned = true;
                    Log.Warn("Editor", $"A copy of the unsaved work could not be kept (it is tried again, without saying so): {e.Message}");
                }
            }
        }
    }

    // Brings one copy back; the reason when it did not.
    private string? Open(RecoveryOffer offer, string text, Func<string, GraphEditorModel?> openGraph)
    {
        RecoveryCopy copy = offer.Copy;
        string? error;
        object key;
        switch (copy.Kind)
        {
            case RecoveryKind.Scene:
                if (!_project.TryRestoreScene(copy.Path, text, out error))
                {
                    return error;
                }

                key = "scene";
                break;
            case RecoveryKind.Prefab:
                if (!_project.TryRestorePrefab(copy.Path!, text, out error))
                {
                    return error;
                }

                key = "prefab " + _project.ActiveStage!.Path;
                break;
            default:
                if (openGraph(copy.Path!) is not { } graph)
                {
                    return "Another graph with unsaved changes is open.";
                }

                if (!graph.Restore(text, out error))
                {
                    return error;
                }

                key = graph;
                break;
        }

        _recovered[key] = offer;
        return null;
    }

    private RecoveryOffer Offer(RecoverySession session, RecoveryCopy copy)
    {
        string name = copy.Kind switch
        {
            RecoveryKind.Scene => copy.Path is null ? "the scene, which has no file yet" : $"the scene {copy.Path}",
            RecoveryKind.Prefab => $"the prefab {copy.Path}",
            _ => $"the graph {copy.Path}",
        };
        return new RecoveryOffer(name, copy.Time, IsNewer(copy)) { Session = session, Copy = copy };
    }

    private bool IsNewer(RecoveryCopy copy)
    {
        try
        {
            return copy.Path is { } path && _project.Session.Files?.TryGetPhysicalPath(path) is { } file && File.Exists(file) && File.GetLastWriteTimeUtc(file) > copy.Time.UtcDateTime;
        }
        catch (Exception e) when (IsProblem(e))
        {
            return false;
        }
    }

    private static bool IsProblem(Exception e) => EditorProject.IsFileProblem(e) || e is InvalidOperationException or ArgumentException or Content.FileSystem.VfsException;
}
