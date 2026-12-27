using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Core.Logging;

namespace Weft.Editor.Assets;

/// <summary>
/// Where the import of each file stands. Looking at one reads the whole file and hashes it, so it is done on a worker, only for the files somebody asks about (<see cref="AssetBrowserModel.StatusOf"/>: the tiles that are on
/// screen, the asset in the inspector), and kept until the files change.
/// </summary>
public sealed partial class AssetBrowserModel
{
    // How long one round of the worker lasts before it hands over what it has: what was asked for meanwhile (the folder was changed) is looked at next, and not after a thousand files nobody sees any more.
    private static readonly TimeSpan s_statusRound = TimeSpan.FromMilliseconds(100);

    private readonly Dictionary<string, AssetStatus> _statuses = new(StringComparer.Ordinal);
    private readonly HashSet<string> _askedStatuses = new(StringComparer.Ordinal); // since the round that runs was started; what a round does not get to is asked for again by whoever shows it
    private StatusRound? _statusRound;

    private sealed record StatusRound(int AssetsVersion, object Session, Task<Dictionary<string, AssetStatus>> Work);

    /// <summary>The worker that looks at statuses now, or null.</summary>
    internal Task? StatusWork => _statusRound?.Work;

    /// <summary>
    /// Where the import of the file at <paramref name="path"/> stands, or null when it is not known yet: it is then looked at on a worker thread, and a later call (the panel asks in every frame) has the answer. It is
    /// forgotten when the files change, and nothing is looked at while an import holds the index. <see cref="AssetStatus.NotImportable"/> is a file no importer takes: an authored document, a script.
    /// </summary>
    public AssetStatus? StatusOf(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        Refresh();
        if (!path.StartsWith("res://", StringComparison.Ordinal))
        {
            return AssetStatus.NotImportable;
        }

        TakeStatuses();
        if (_statuses.TryGetValue(path, out AssetStatus status))
        {
            return status;
        }

        _askedStatuses.Add(path);
        LookAtStatuses();
        return null;
    }

    private void TakeStatuses()
    {
        if (_statusRound is not { Work.IsCompleted: true } round)
        {
            return;
        }

        _statusRound = null;
        if (round.AssetsVersion == _seenVersion && ReferenceEquals(round.Session, _seenSession))    // otherwise the files changed since: what it saw may be the old ones
        {
            foreach ((string path, AssetStatus status) in round.Work.Result)
            {
                _statuses[path] = status;
            }
        }
    }

    private void LookAtStatuses()
    {
        if (_statusRound is not null || Files is not { } files || _project.ImportGate.IsHeld)
        {
            return;
        }

        string[] paths = [.. _askedStatuses];
        _askedStatuses.Clear();
        IReadOnlyList<IAssetImporter> importers = _project.Importers;
        ImportGate gate = _project.ImportGate;
        _statusRound = new StatusRound(_seenVersion, _project.Session, Task.Run(() => LookAt(files, importers, gate, paths)));
    }

    // On the worker. It shares only the file system with the editor, and stops before the next file when an importer (or a move, a deletion) takes the gate.
    private static Dictionary<string, AssetStatus> LookAt(VirtualFileSystem files, IReadOnlyList<IAssetImporter> importers, ImportGate gate, string[] paths)
    {
        var found = new Dictionary<string, AssetStatus>(StringComparer.Ordinal);
        var importer = new AssetImporter(files, importers);
        IReadOnlyDictionary<string, ImportEntry>? index = null;
        long started = Stopwatch.GetTimestamp();
        foreach (string path in paths)
        {
            if (gate.IsHeld || (found.Count > 0 && Stopwatch.GetElapsedTime(started) > s_statusRound))
            {
                break;
            }

            try
            {
                index ??= AssetImporter.LoadIndexBySource(files);
                found[path] = importer.StatusOf(path["res://".Length..], index);
            }
            catch (ObjectDisposedException)
            {
                break;      // the session ended (Play, Stop), and its files with it
            }
#pragma warning disable CA1031 // One file that cannot be read, whatever the reason, must not leave the others without a status.
            catch (Exception e) when (e is not OutOfMemoryException)
#pragma warning restore CA1031
            {
                Log.Warn("Editor", $"{path}: its import status could not be read: {e.Message}");
                found[path] = AssetStatus.Stale;
            }
        }

        return found;
    }
}
