using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Weft.Content;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Core.Assets;
using Weft.Core.Logging;

namespace Weft.Editor.Assets;

/// <summary>What an <see cref="ImportJob"/> did. Built by the worker before the job is marked ended, so the main thread reads it whole.</summary>
/// <param name="Copied">The files now in the project (virtual paths).</param>
/// <param name="Imported">The assets that were imported, as virtual paths.</param>
/// <param name="Failed">The files that were not copied or not imported, with the reason; the ones that were copied stay in place (the asset browser's <i>Re-import</i> tries again).</param>
/// <param name="Reassigned">The assets whose <c>.wimp</c> came with a UID that another asset of the project has, and got a new one (the path, the old UID, the new).</param>
/// <param name="NotImported">The project has never been imported (it has no <c>imported/index.xml</c>), so the files were copied and not imported: it loads its files from their sources, and importing a first file would make the reloader import the whole project on the main thread.</param>
/// <param name="Cancelled">The job was cancelled before it was done: what was copied stays, nothing was undone.</param>
/// <param name="Error">An unexpected failure that ended the job.</param>
public sealed record ImportJobReport(
    IReadOnlyList<string> Copied,
    IReadOnlyList<string> Imported,
    IReadOnlyList<(string Path, string Message)> Failed,
    IReadOnlyList<(string Path, AssetUid Old, AssetUid New)> Reassigned,
    bool NotImported,
    bool Cancelled,
    string? Error)
{
    /// <summary>Everything was copied and imported.</summary>
    public bool Success => !Cancelled && Error is null && Failed.Count == 0;

    /// <summary>The assets of <see cref="Imported"/> and <see cref="Failed"/> as they were on disk when the job read them. One whose settings somebody changed while it was being imported is not in it: it has to be looked at again.</summary>
    internal IReadOnlyDictionary<string, AssetStamp> Read { get; init; } = new Dictionary<string, AssetStamp>();
}

/// <summary>An asset as it is on disk: when its source and its <c>.wimp</c> were written and how long they are (-1 for one that is not there). The two together say whether the asset changed.</summary>
internal readonly record struct AssetStamp(FileStamp Source, FileStamp Sidecar)
{
    public static AssetStamp Of(VirtualFileSystem files, string asset) => new(FileStamp.Of(files, asset), FileStamp.Of(files, asset + ImportSidecar.Suffix));
}

/// <summary>When a file was written and how long it is, -1 when it is not there.</summary>
internal readonly record struct FileStamp(long Ticks, long Length)
{
    public static FileStamp Of(VirtualFileSystem files, string path)
    {
        var info = files.TryGetPhysicalPath(path) is { } real ? new FileInfo(real) : null;
        return info is { Exists: true } ? new FileStamp(info.LastWriteTimeUtc.Ticks, info.Length) : new FileStamp(-1, -1);
    }
}

/// <summary>
/// Copies the files of a <see cref="DropPlan"/> into the project and imports them, on a worker thread, so that a big model or a Basis encode does not stop the editor.
/// <para>
/// <b>Threads.</b> The job is started on the main thread and runs on one worker. It shares with the main thread only: (1) the project's <see cref="VirtualFileSystem"/> (safe: its mount list is guarded, the
/// folders it writes to are not touched by the editor meanwhile except to read), (2) the progress fields, written by the worker and read by the main thread through <see cref="Volatile"/>, (3) the
/// cancel flag, the other way, and (4) the end: the worker builds the <see cref="Report"/>, then publishes it with a volatile write of the state, and the main thread reads the report only after it saw the
/// state ended. The worker touches nothing else of the editor (no world, no session, no GPU, no ImGui).
/// </para>
/// <para>
/// <b>The importer.</b> The caller holds the <see cref="ImportGate"/> for the job: the hot reloader and the asset browser import through the same index, so none of them runs while the job does. The job gives
/// the gate back, from the worker, as its last act (<c>release</c>).
/// </para>
/// </summary>
public sealed class ImportJob
{
    private const string LogCategory = "Import";

    private readonly VirtualFileSystem _files;
    private readonly IReadOnlyList<IAssetImporter> _importers;
    private readonly IDropTargets _targets;
    private readonly DropPlan _plan;
    private readonly Action _release;
    private readonly string? _reimport;  // the one asset a re-import job imports again (a virtual path); null for a job that copies a drop
    private int _total;
    private int _done;
    private string _current = "";
    private int _cancel;
    private readonly Dictionary<string, AssetStamp> _read = new(StringComparer.Ordinal); // the assets as they were when they were read (worker only, until the report)
    private bool _stopped;               // the worker saw the cancel and left the work half done (worker only)
    private bool _notImported;           // the project has no import index: nothing was imported (worker only)
    private int _state;                  // 0 not started, 1 running, 2 ended
    private ImportJobReport? _report;
    private Task _task = Task.CompletedTask;

    /// <summary>The job for <paramref name="plan"/>. <paramref name="release"/> gives the importer gate back once the work is over, whatever happened.</summary>
    public ImportJob(VirtualFileSystem files, IReadOnlyList<IAssetImporter> importers, IDropTargets targets, DropPlan plan, Action release)
    {
        _files = files ?? throw new ArgumentNullException(nameof(files));
        _importers = importers ?? throw new ArgumentNullException(nameof(importers));
        _targets = targets ?? throw new ArgumentNullException(nameof(targets));
        _plan = plan ?? throw new ArgumentNullException(nameof(plan));
        _release = release ?? throw new ArgumentNullException(nameof(release));
        _total = plan.Files.Count + plan.Importable.Count();
    }

    /// <summary>
    /// A job that imports the one asset at <paramref name="path"/> (a virtual path under <c>res://</c>) again, whether or not it changed, and copies nothing: what the asset browser's <i>Re-import</i> and the import
    /// settings panel's <i>Apply and re-import</i> start. It is the same worker with the same rules as a drop's (the gate is held for it and given back by <paramref name="release"/>, the editor stays responsive),
    /// and it imports even a project that was never imported, which is how such a project is started. <see cref="Report"/> lists the asset in <see cref="ImportJobReport.Imported"/> or <see cref="ImportJobReport.Failed"/>
    /// (with the importer's own message); a failed import leaves the artifact the asset had.
    /// </summary>
    public ImportJob(VirtualFileSystem files, IReadOnlyList<IAssetImporter> importers, string path, Action release)
        : this(files, importers, new NoTargets(), DropPlan.Empty, release)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!path.StartsWith("res://", StringComparison.Ordinal))
        {
            throw new ArgumentException($"'{path}' is not a path under res://: only the game's own files are imported from the editor.", nameof(path));
        }

        _reimport = path;
        _total = 1;
    }

    /// <summary>
    /// A job that imports what <paramref name="changed"/> (virtual paths, as the watcher or the editor's own writes name them: a source, or its <c>.wimp</c>) left out of date, and nothing else: the ones an importer takes whose
    /// artifact is missing or not current are imported, the ones that are current, deleted or taken by no importer are left alone, and so is the rest of the project, but the assets that were imported before and depend
    /// on a changed file (a shader module a visual shader imports) are imported again. It is what the editor starts by itself (see <see cref="AutoImporter"/>); it copies nothing and works the same on a project that was never imported.
    /// </summary>
    public ImportJob(VirtualFileSystem files, IReadOnlyList<IAssetImporter> importers, IReadOnlyList<string> changed, Action release)
        : this(files, importers, new NoTargets(), DropPlan.Empty, release)
    {
        ArgumentNullException.ThrowIfNull(changed);
        _changed = [.. changed];
        _total = _changed.Count;
    }

    /// <summary>The paths an automatic job looks at (see the constructor), or null for any other job.</summary>
    public IReadOnlyList<string>? Changed => _changed;

    private readonly List<string>? _changed;

    /// <summary>The asset a re-import job imports again (a virtual path), or null for a job that copies a drop.</summary>
    public string? ReimportPath => _reimport;

    /// <summary>The job is on its way: started and not ended.</summary>
    public bool IsRunning => Volatile.Read(ref _state) == 1;

    /// <summary>The job ended (done, cancelled or failed): <see cref="Report"/> is there.</summary>
    public bool IsEnded => Volatile.Read(ref _state) == 2;

    /// <summary>The steps the job has (one to copy each file, one to import each importable one).</summary>
    public int Total => Volatile.Read(ref _total);

    /// <summary>The steps done.</summary>
    public int Done => Volatile.Read(ref _done);

    /// <summary>What the job is doing now (<c>copying res://models/car.glb</c>).</summary>
    public string Current => Volatile.Read(ref _current);

    /// <summary>The plan the job runs.</summary>
    public DropPlan Plan => _plan;

    /// <summary>What happened; null until <see cref="IsEnded"/>.</summary>
    public ImportJobReport? Report => IsEnded ? Volatile.Read(ref _report) : null;

    /// <summary>The worker's task, for tests and for waiting at shutdown.</summary>
    public Task Completion => _task;

    /// <summary>Starts the worker. Once.</summary>
    public void Start()
    {
        if (Interlocked.CompareExchange(ref _state, 1, 0) != 0)
        {
            throw new InvalidOperationException("The job was started already.");
        }

        _task = Task.Factory.StartNew(Work, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    /// <summary>Asks the job to stop at the next file. What was copied stays.</summary>
    public void Cancel() => Volatile.Write(ref _cancel, 1);

    /// <summary>Waits for the job to end, up to <paramref name="timeout"/>; true when it did.</summary>
    public bool Wait(TimeSpan timeout) => _task.Wait(timeout);

    private bool Cancelled => Volatile.Read(ref _cancel) != 0;

    private void Step(string what)
    {
        Volatile.Write(ref _current, what);
        Log.Info(LogCategory, what);
    }

    private void Advance() => Interlocked.Increment(ref _done);

    /// <summary>The worker's body. Nothing may escape it: a worker that throws would end the process.</summary>
    private void Work()
    {
        var copied = new List<string>();
        var imported = new List<string>();
        var failed = new List<(string, string)>();
        var reassigned = new List<(string, AssetUid, AssetUid)>();
        string? error = null;
        bool finished = false;
        try
        {
            if (_reimport is not null)
            {
                ImportFiles([_reimport], imported, failed);
            }
            else if (_changed is not null)
            {
                ImportChanged(imported, failed);
            }
            else
            {
                CopyAll(copied, failed, reassigned);
                if (!_stopped)
                {
                    ImportAll(copied, imported, failed);
                }
            }

            finished = true;
        }
#pragma warning disable CA1031 // The worker's last line of defence: whatever went wrong is the report's error, and the editor goes on.
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            error = e.Message;
            Log.Error(LogCategory, $"The import stopped: {e}");
        }
#pragma warning restore CA1031
        finally
        {
            // An exception nothing above handles (out of memory) must not read as a success.
            error ??= finished ? null : "The import ended unexpectedly.";
            Volatile.Write(ref _report, new ImportJobReport(copied, imported, failed, reassigned, _notImported, _stopped && error is null, error) { Read = _read });
            Volatile.Write(ref _current, "");
            Volatile.Write(ref _state, 2);   // published after the report: the main thread reads the report only once it sees this
            _release();                      // the importer gate: given back last, so nothing that sees it free can still be running
        }
    }

    private void CopyAll(List<string> copied, List<(string, string)> failed, List<(string, AssetUid, AssetUid)> reassigned)
    {
        HashSet<AssetUid>? used = null; // the UIDs the project's sidecars have; read once, and only when a sidecar comes along
        foreach (PlannedFile file in _plan.Files)
        {
            if (Cancelled)
            {
                _stopped = true;
                return;
            }

            Step($"Copying {file.Target}");
            try
            {
                byte[]? read = ReadSource(file);
                if (read is null)
                {
                    _stopped = true; // cancelled in the middle of a big file
                    return;
                }

                byte[] bytes = read;
                if (file.IsCompanion && file.Target.EndsWith(ImportSidecar.Suffix, StringComparison.OrdinalIgnoreCase))
                {
                    bytes = FreshUid(file, bytes, ref used, reassigned);
                }

                Write(file, bytes);
                copied.Add(file.Target);
            }
#pragma warning disable CA1031 // One file's failure, whatever it is, must not stop the others: it is this file's entry in the report.
            catch (Exception e) when (e is not OutOfMemoryException)
#pragma warning restore CA1031
            {
                failed.Add((file.Target, e.Message));
                Log.Error(LogCategory, $"{file.Target}: not copied: {e.Message}");
            }

            Advance();
        }
    }

    /// <summary>
    /// Reads the dropped file again, checking that it is still what the plan accepted, so that nothing the user (or another program) did since can hold the worker or grow the memory it takes: the size has to be the
    /// one the plan saw (a pipe or a device reports none, so a file swapped for one is refused before it is opened, as is one that grew), a link is refused, and exactly that many bytes are read, in 1 MB
    /// chunks with a look at the cancel between them. Null when the job was cancelled meanwhile.
    /// </summary>
    private byte[]? ReadSource(PlannedFile file)
    {
        const int Chunk = 1024 * 1024;
        if (DropPlan.IsLink(file.Source))
        {
            throw new IOException($"{file.Source} became a link since it was dropped.");
        }

        if (new FileInfo(file.Source) is not { Exists: true } info || info.Length != file.Length)
        {
            throw new IOException($"{file.Source} changed since it was dropped.");
        }

        using var stream = new FileStream(file.Source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
        if (stream.Length != file.Length)
        {
            throw new IOException($"{file.Source} changed since it was dropped.");
        }

        byte[] bytes = new byte[file.Length]; // never more than the plan accepted (at most DropPlan.MaxFileBytes)
        for (int done = 0; done < bytes.Length;)
        {
            if (Cancelled)
            {
                return null;
            }

            int read = stream.Read(bytes, done, Math.Min(Chunk, bytes.Length - done));
            if (read == 0)
            {
                throw new IOException($"{file.Source} became shorter while it was being copied.");
            }

            done += read;
        }

        return bytes;
    }

    /// <summary>
    /// Writes the file, never over one the plan did not mean to replace: something that is at the target now, and was not when the plan was made (another program, a second drop), is left alone and
    /// reported. The write itself is the file system's: whole or not at all.
    /// </summary>
    private void Write(PlannedFile file, byte[] bytes)
    {
        if (!file.Replaces && _targets.Exists(file.Target))
        {
            throw new IOException($"{file.Target} appeared in the project while the files were being copied, so it was not overwritten.");
        }

        _files.WriteAllBytes(file.Target, bytes);
    }

    /// <summary>
    /// The sidecar's text with a new UID when its UID is one the project's assets already have (a copy of an asset and its settings, or the same drop twice), so that two assets never share one; the
    /// importer would tell them apart later, but not before the copy has been listed under the original's UID. A sidecar without a UID, or with a UID nobody has, is copied as it is.
    /// </summary>
    private byte[] FreshUid(PlannedFile file, byte[] bytes, ref HashSet<AssetUid>? used, List<(string, AssetUid, AssetUid)> reassigned)
    {
        string text = new System.Text.UTF8Encoding(false).GetString(bytes);
        AssetUid uid = ImportSidecar.ReadUid(text);
        if (uid.IsNone)
        {
            return bytes;
        }

        used ??= UidsInUse();
        if (used.Add(uid))
        {
            return bytes;
        }

        AssetUid fresh = AssetUid.New();
        used.Add(fresh);
        string asset = file.Target[..^ImportSidecar.Suffix.Length];
        reassigned.Add((asset, uid, fresh));
        Log.Info(LogCategory, $"{asset} came with the UID {uid}, which another asset has: it has the new UID {fresh}.");
        return new System.Text.UTF8Encoding(false).GetBytes(ImportSidecar.RenewSubAssetUids(ImportSidecar.SetUid(text, fresh))); // a copy shares no sub-asset UIDs with its original either
    }

    private HashSet<AssetUid> UidsInUse()
    {
        var used = new HashSet<AssetUid>();
        foreach (string sidecar in _files.EnumerateFiles("res://", "*" + ImportSidecar.Suffix, recursive: true))
        {
            if (VfsPath.IsUnder(sidecar, "res://" + AssetImporter.CacheFolder))
            {
                continue;
            }

            try
            {
                if (ImportSidecar.ReadUid(new System.Text.UTF8Encoding(false).GetString(_files.ReadAllBytes(sidecar))) is { IsNone: false } uid)
                {
                    used.Add(uid);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // A sidecar that cannot be read has a UID we cannot know; the importer's own pass tells copies apart at the next full import.
            }
        }

        return used;
    }

    private void ImportAll(List<string> copied, List<string> imported, List<(string, string)> failed)
    {
        // A project that was never imported loads its files from their sources, and the hot reloader leaves it so until an import index exists. A drop does not start that: nothing is imported here, the files are in
        // the project. The editor's own import (AutoImporter) sees them a moment later and imports those files, and only them, without making the rest of the project be imported.
        if (!_files.FileExists("res://" + AssetImporter.CacheFolder + "/index.xml"))
        {
            _notImported = true;
            Log.Info(LogCategory, "The project has not been imported: the files were added, and are loaded from their sources like the rest of it.");
            return;
        }

        HashSet<string> there = [.. copied];
        ImportFiles(_plan.Importable.Select(f => f.Target).Where(there.Contains), imported, failed);
    }

    private void ImportChanged(List<string> imported, List<(string, string)> failed)
    {
        var importer = new AssetImporter(_files, _importers);
        IReadOnlyDictionary<string, ImportEntry> index = AssetImporter.LoadIndexBySource(_files);
        var due = new List<string>();
        var looked = new HashSet<string>(StringComparer.Ordinal);
        foreach (string target in _changed!)
        {
            if (Cancelled)
            {
                _stopped = true;
                return;
            }

            Step($"Looking at {target}");
            if (AutoImporter.SourceOf(target) is { } source && looked.Add(source) && StatusOrNull(importer, source, index) is { } status && status is AssetStatus.NotImported or AssetStatus.Stale)
            {
                due.Add("res://" + source);
            }

            Advance();
        }

        // What was imported before and depends on what changed (not on a file of the changed list itself) is out of date too: it is imported again with the rest. Only those are read: the rest of the project is not looked at.
        HashSet<string> changed = [.. looked];
        foreach (ImportEntry entry in index.Values.Where(e => e.Dependencies.Any(changed.Contains)))
        {
            if (Cancelled)
            {
                _stopped = true;
                return;
            }

            if (looked.Add(entry.Source) && StatusOrNull(importer, entry.Source, index) == AssetStatus.Stale)
            {
                due.Add("res://" + entry.Source);
            }
        }

        Interlocked.Add(ref _total, due.Count);
        ImportFiles(due, imported, failed);
    }

    private static AssetStatus? StatusOrNull(AssetImporter importer, string source, IReadOnlyDictionary<string, ImportEntry> index)
    {
        try
        {
            return importer.StatusOf(source, index);
        }
        catch (Exception e) when (e is IOException or ContentException or UnauthorizedAccessException)
        {
            return null; // a file that cannot be read now (still being written, say) is looked at when it changes again
        }
    }

    private void ImportFiles(IEnumerable<string> targets, List<string> imported, List<(string, string)> failed)
    {
        var importer = new AssetImporter(_files, _importers);
        foreach (string target in targets)
        {
            if (Cancelled)
            {
                _stopped = true;
                return;
            }

            Step($"Importing {target}");
            string asset = target;
            FileStamp source = FileStamp.Of(_files, asset);     // before anything is read: what is saved from here on is another version of the file
            string? settings = SettingsOf(asset);
            importer.Progress = detail => Volatile.Write(ref _current, $"Importing {asset} ({detail})"); // "texture 12/72: floor.png", for the status line only: the log has the step above
            try
            {
                ImportReport report = importer.Reimport(target["res://".Length..]);
                foreach ((string file, string message) in report.Failed)
                {
                    failed.Add(("res://" + file, message));
                    Log.Error(LogCategory, $"res://{file}: not imported: {message}");
                }

                imported.AddRange(report.Imported.Select(s => "res://" + s));
            }
#pragma warning disable CA1031 // As above: an importer that throws anything fails its own file only.
            catch (Exception e) when (e is not OutOfMemoryException)
#pragma warning restore CA1031
            {
                failed.Add((target, e.Message));
                Log.Error(LogCategory, $"{target}: not imported: {e.Message}");
            }

            // The import writes the sidecar itself (the UID, the hash of the source), so the sidecar counts as it is now, unless the settings in it are other ones: those are somebody's, saved meanwhile.
            FileStamp sidecar = FileStamp.Of(_files, asset + ImportSidecar.Suffix);
            if (settings is not null && SettingsOf(asset) == settings)
            {
                _read[asset] = new AssetStamp(source, sidecar);
            }

            Advance();
        }
    }

    // What the asset's .wimp says without what the importer writes into it, or null when it cannot be read now.
    private string? SettingsOf(string asset)
    {
        try
        {
            string path = asset + ImportSidecar.Suffix;
            return _files.FileExists(path) ? ImportSettings.KeyText(_files.ReadAllText(path)) : "";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The targets of a job that copies nothing: it asks no question about the project's files.</summary>
    private sealed class NoTargets : IDropTargets
    {
        public bool Exists(string virtualPath) => false;

        public bool IsFolder(string virtualPath) => false;

        public IEnumerable<string> Names(string virtualFolder) => [];

        public bool IsLink(string virtualPath) => false;

        public bool CanWrite(string virtualPath) => false;
    }
}
