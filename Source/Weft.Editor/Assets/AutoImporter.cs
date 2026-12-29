using System;
using System.Collections.Generic;
using System.Linq;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Core.Logging;
using Weft.Host;

namespace Weft.Editor.Assets;

/// <summary>
/// Imports what is made or changed in the project while the editor runs, by itself: a visual shader made from the Assets panel's New menu, a graph that was saved, a texture or a model copied into the folder by another
/// program. It is told what changed from two sides, which may both say the same file (the second finds it imported already and does nothing): the editor's own writes (<see cref="Note"/>), at once, and the hot reloader
/// (<see cref="Defer"/>, which the editor puts in <see cref="HotReloader.DeferImport"/>), when the file watcher has seen it.
/// <para>
/// <b>What and when.</b> What changed is gathered while another import runs or the game is playing, and imported by one <see cref="ImportJob"/> on a worker thread (so that a model or a texture never stops the window) as
/// soon as the importer is free and the game is not playing. <see cref="Candidates"/> is the cheap decision, made on the main thread from the path alone; the job reads the files and imports only what has no
/// current artifact (<see cref="AssetStatus"/>), plus what was imported before and depends on it. What the hot reloader would raise once the import has ended (the model is read again, a material follows its shader) is
/// held until then. Re-import in the Assets panel stays, for a file the importer refused and for importing again by hand.
/// </para>
/// </summary>
public sealed class AutoImporter(EditorProject project)
{
    private const string LogCategory = "Import";

    private readonly List<string> _pending = [];                              // what changed and has no job yet (virtual paths, once each)
    private readonly List<(Action After, IReadOnlyList<string> Paths, ScriptSession Session)> _afters = []; // what the hot reloader raises once the pending files are imported
    private ImportJob? _job;
    private List<(Action After, IReadOnlyList<string> Paths, ScriptSession Session)> _jobAfters = [];
    private readonly Dictionary<string, AssetStamp> _settled = new(StringComparer.Ordinal); // what an ended job imported or tried to, as the files were when it read them (see Settle)

    /// <summary>Files wait for a job: something changed that no import has taken yet.</summary>
    public bool HasPending => _pending.Count > 0 || _afters.Count > 0;

    /// <summary>The job that imports what changed is running.</summary>
    public bool IsRunning => _job is { IsRunning: true };

    /// <summary>A line for the console while the job runs (<c>Importing 1/2: res://shaders/water.vshd</c>), or null.</summary>
    public string? Status => _job is { IsRunning: true } job ? $"Importing {Math.Min(job.Done + 1, job.Total)}/{job.Total}: {job.Current}" : null;

    /// <summary>How far the running job is, 0 to 1, or null when none runs.</summary>
    public float? Progress => _job is { IsRunning: true } job && job.Total > 0 ? (float)job.Done / job.Total : null;

    /// <summary>
    /// The paths among <paramref name="paths"/> that an automatic import has to look at: files of the game itself (<c>res://</c>), not in the import cache and not hidden, whose extension an importer takes (a sidecar
    /// stands for the asset it belongs to), and the <c>.bin</c> buffers of the models. Decided from the names alone; whether a file is out of date is the job's to read. Each asset once, in order.
    /// </summary>
    public static IReadOnlyList<string> Candidates(IEnumerable<string> paths, IReadOnlyList<IAssetImporter> importers)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(importers);
        string[] extensions = [AssetFormats.GltfBuffer.Extension, AssetFormats.ObjMaterial.Extension, .. importers.SelectMany(i => i.Extensions)]; // nothing imports a buffer or material library, and the model that reads it is imported again
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string path in paths)
        {
            if (SourceOf(path) is { } source && extensions.Any(e => source.EndsWith(e, StringComparison.OrdinalIgnoreCase)) && seen.Add(source))
            {
                result.Add("res://" + source);
            }
        }

        return result;
    }

    /// <summary>
    /// The asset (relative to <c>res://</c>) that a changed path means: the path itself, or the file a <c>.wimp</c> sidecar belongs to. Null for a path that is not under <c>res://</c>, in the import cache or hidden
    /// (a segment that starts with a dot).
    /// </summary>
    public static string? SourceOf(string path)
    {
        if (path is null || !path.StartsWith("res://", StringComparison.Ordinal))
        {
            return null;
        }

        string source = path["res://".Length..];
        if (source.EndsWith(ImportSidecar.Suffix, StringComparison.OrdinalIgnoreCase))
        {
            source = source[..^ImportSidecar.Suffix.Length];
        }

        return source.Length == 0 || source.StartsWith(AssetImporter.CacheFolder + "/", StringComparison.Ordinal) || source.Split('/').Any(segment => segment.StartsWith('.')) ? null : source;
    }

    /// <summary>The editor wrote or changed these files itself: they are imported as soon as the importer is free.</summary>
    public void Note(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        foreach (string path in Candidates(paths, project.Importers))
        {
            if (!_pending.Contains(path))
            {
                _pending.Add(path);
            }
        }
    }

    /// <summary>
    /// The hot reloader's side (<see cref="HotReloader.DeferImport"/>): the watcher saw <paramref name="paths"/> change. Takes them over (true) unless the game is playing (false: the reloader imports in place, as a
    /// running game needs it at once). <paramref name="after"/> runs on the main thread when what was gathered has been imported, at once when there is nothing to import.
    /// </summary>
    public bool Defer(IReadOnlyList<string> paths, Action after)
    {
        ArgumentNullException.ThrowIfNull(after);
        if (project.IsPlaying)
        {
            return false;
        }

        IReadOnlyList<string> candidates = Candidates(paths, project.Importers);
        if (candidates.Count == 0 && !HasPending && _job is null)
        {
            after();
            return true;
        }

        Note(candidates);
        _afters.Add((after, candidates, project.Session));
        return true;
    }

    /// <summary>Called every frame, after the hot reloader: takes the job that ended (its after-actions run, the lists look at the files again) and starts the next when files wait and the importer is free.</summary>
    public void Update()
    {
        if (_job is { IsEnded: true } ended)
        {
            Finish(ended);
        }

        if (_job is null && HasPending && !project.IsPlaying)
        {
            Start();
        }
    }

    /// <summary>
    /// An import job of the editor ended (<see cref="EditorProject.ReleaseJob"/>): what it imported, or tried to import and failed, is remembered as it was when the job read it (<see cref="ImportJobReport.Read"/>).
    /// A change the watcher reports for one of those files afterwards (the job's own writes: the settings file that Apply and re-import saved, the files a drop copied) is not imported again unless the file
    /// changed since the job read it: so a failed import is not tried over and over by itself, a job is not followed by a second one that imports what it just did, and a file saved while it was being imported is.
    /// </summary>
    internal void Settle(ImportJobReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        foreach (string path in report.Imported.Concat(report.Failed.Select(f => f.Path)))
        {
            if (SourceOf(path) is { } source)
            {
                string asset = "res://" + source;
                if (report.Read.TryGetValue(asset, out AssetStamp read))
                {
                    _settled[asset] = read;
                }
                else
                {
                    _settled.Remove(asset);
                }
            }
        }
    }

    // True when the asset is as the last job that looked at it left it.
    private bool Settled(string asset) => _settled.TryGetValue(asset, out AssetStamp stamp) && project.Session.Files is { } files && stamp == AssetStamp.Of(files, asset);

    private void Start()
    {
        _pending.RemoveAll(Settled);
        if (_pending.Count == 0)
        {
            // Nothing is left to import: what waited for it is done now.
            List<(Action After, IReadOnlyList<string> Paths, ScriptSession Session)> waiting = [.. _afters];
            _afters.Clear();
            RunAfters(waiting);
            return;
        }

        List<string> changed = [.. _pending];
        if (!project.TryStartAutoImport(changed, out ImportJob? job))
        {
            return;     // the importer is busy: tried again next frame, with what changed meanwhile
        }

        _job = job;
        _jobAfters = [.. _afters];
        _pending.Clear();
        _afters.Clear();
    }

    private void Finish(ImportJob job)
    {
        ImportJobReport report = job.Report!;
        _job = null;
        List<(Action After, IReadOnlyList<string> Paths, ScriptSession Session)> afters = _jobAfters;
        _jobAfters = [];
        project.ReleaseJob();   // the lists and statuses look at the files again

        if (report.Imported.Count > 0)
        {
            Log.Info(LogCategory, $"Imported {string.Join(", ", report.Imported.Select(VfsPath.FileName))}.");
        }

        if (report.Error is not null)
        {
            Log.Error(LogCategory, $"The import stopped: {report.Error}");
        }

        foreach ((string path, string message) in report.Failed)
        {
            Log.Error(LogCategory, $"{path} was not imported: {message} (Re-import in the Assets panel tries again)");
        }

        RunAfters(afters);
        HashSet<string> told = [.. afters.SelectMany(static a => a.Paths)];
        project.Session.Reloader?.NotifyImported([.. report.Imported.Where(path => !told.Contains(path))]);
    }

    private void RunAfters(List<(Action After, IReadOnlyList<string> Paths, ScriptSession Session)> afters)
    {
        foreach ((Action after, _, ScriptSession session) in afters)
        {
            if (ReferenceEquals(session, project.Session))    // what asked was a session that is gone (Play, Stop): nothing is left to tell
            {
                after();
            }
        }
    }

    /// <summary>The project is closing: the job that runs is asked to stop.</summary>
    public void Cancel() => _job?.Cancel();
}
