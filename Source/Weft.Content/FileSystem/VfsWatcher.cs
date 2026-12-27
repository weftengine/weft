using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using Weft.Core.Logging;

namespace Weft.Content.FileSystem;

/// <summary>
/// Notices when files of a <see cref="VirtualFileSystem"/> change, for hot reload. It watches every folder that backs a mount (zips and packs do not change under a running game) and gives
/// the changes as virtual paths: the one the file has through the mount it was found in, and every other path that is a view of it (a package at <c>res://packages/core</c> is also
/// <c>mod://core</c>). Saving a file usually makes several events (a temporary file, a rename, a write): a path is reported once, after it has been quiet for <c>debounce</c>.
/// Files and folders whose name starts with a dot, and editors' temporary files, are ignored. Create it after the mounts; call <see cref="TakeChanges"/> from the thread that owns what is reloaded.
/// </summary>
public sealed class VfsWatcher : IDisposable
{
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly ConcurrentDictionary<string, long> _pending = new(StringComparer.Ordinal);
    private readonly Mount[] _mounts;
    private readonly TimeSpan _debounce;
    private readonly Lock _lostLock = new();
    private readonly HashSet<string> _said = [];
    private DateTime _lookedAt = DateTime.UtcNow;

    public VfsWatcher(VirtualFileSystem files, TimeSpan? debounce = null)
    {
        _mounts = [.. files.Mounts];
        _debounce = debounce ?? TimeSpan.FromMilliseconds(150);
        foreach (Mount mount in _mounts.Where(m => m.Source is DirectorySource))
        {
            var source = (DirectorySource)mount.Source;
            if (!Directory.Exists(source.Root))
            {
                continue;
            }

            var watcher = new FileSystemWatcher(source.Root)
            {
                IncludeSubdirectories = true,
                InternalBufferSize = 65536,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime,
            };
            watcher.Changed += (_, e) => Note(source.Root, mount.Prefix, e.FullPath);
            watcher.Created += (_, e) => NoteCreated(source.Root, mount.Prefix, e.FullPath);
            watcher.Deleted += (_, e) => Note(source.Root, mount.Prefix, e.FullPath);
            watcher.Renamed += (_, e) =>
            {
                Note(source.Root, mount.Prefix, e.OldFullPath);
                NoteCreated(source.Root, mount.Prefix, e.FullPath);
            };
            watcher.Error += (_, e) => Lost(source.Root, mount.Prefix, e.GetException());
            try
            {
                watcher.EnableRaisingEvents = true;
            }
            catch (IOException e)
            {
                watcher.Dispose();
                Lost(source.Root, mount.Prefix, e);
                continue;
            }

            _watchers.Add(watcher);
        }
    }

    /// <summary>The paths that changed and have been quiet for the debounce time, sorted; each is returned once.</summary>
    public IReadOnlyList<string> TakeChanges()
    {
        var ready = new List<string>();
        foreach (KeyValuePair<string, long> entry in _pending)
        {
            if (Stopwatch.GetElapsedTime(entry.Value) >= _debounce && _pending.TryRemove(entry))
            {
                ready.Add(entry.Key);
            }
        }

        ready.Sort(StringComparer.Ordinal);
        return ready;
    }

    /// <summary>
    /// A new file or folder. The files already inside a new folder are noted too: the operating system starts watching the folder a moment after it exists, so what was put in it in that
    /// moment (a folder copied in, a file made right after its folder) would be missed.
    /// </summary>
    private void NoteCreated(string root, string prefix, string fullPath)
    {
        Note(root, prefix, fullPath);
        try
        {
            if (Directory.Exists(fullPath))
            {
                foreach (string file in Directory.EnumerateFiles(fullPath, "*", SearchOption.AllDirectories))
                {
                    Note(root, prefix, file);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The folder went away again: its removal is a change of its own.
        }
    }

    /// <summary>
    /// The operating system did not tell all of what changed under <paramref name="root"/>. More at once than its list holds (another branch checked out, a folder of exports): the files written since the last time are looked
    /// for, and are changes. A folder it does not watch (the limit of the system): nothing can be done but to say so.
    /// </summary>
    internal void Lost(string root, string prefix, Exception error)
    {
        lock (_lostLock)
        {
            if (error is not InternalBufferOverflowException)
            {
                if (_said.Add(error.Message))
                {
                    Log.Warn("HotReload", $"Changes of some files under {prefix} are not noticed, and are not reloaded while the program runs: {error.Message}");
                }

                return;
            }

            Log.Warn("HotReload", $"More files under {prefix} changed at once than the system keeps track of. The ones that were written are reloaded; one that was only deleted or moved may not be noticed.");
            DateTime since = _lookedAt;
            _lookedAt = DateTime.UtcNow;
            try
            {
                foreach (FileInfo file in new DirectoryInfo(root).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
                {
                    if (file.LastWriteTimeUtc >= since)
                    {
                        Note(root, prefix, file.FullName);
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log.Warn("HotReload", $"{prefix} could not be looked through: {e.Message}");
            }
        }
    }

    private void Note(string root, string prefix, string fullPath)
    {
        string relative = Path.GetRelativePath(root, fullPath).Replace('\\', '/');
        if (relative == "." || relative.Split('/').Any(IsIgnored))
        {
            return;
        }

        long now = Stopwatch.GetTimestamp();
        string virtualPath = prefix.EndsWith('/') ? prefix + relative : prefix + "/" + relative;
        _pending[virtualPath] = now;
        foreach (Mount mount in _mounts)
        {
            if (mount.Source is VfsSubtreeSource view && VfsPath.IsUnder(virtualPath, view.Root) && virtualPath != view.Root)
            {
                string inside = virtualPath[view.Root.Length..].TrimStart('/');
                _pending[mount.Prefix.EndsWith('/') ? mount.Prefix + inside : mount.Prefix + "/" + inside] = now;
            }
        }
    }

    private static bool IsIgnored(string name) =>
        name.StartsWith('.') || name.EndsWith('~') || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".swp", StringComparison.OrdinalIgnoreCase);

    public void Dispose()
    {
        foreach (FileSystemWatcher watcher in _watchers)
        {
            watcher.Dispose();
        }

        _watchers.Clear();
    }
}
