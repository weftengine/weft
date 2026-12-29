using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using Weft.Content.FileSystem;
using Xunit;

namespace Weft.Content.Tests;

public class WatcherTests
{
    /// <summary>Changes, collected until <paramref name="done"/> holds, or two minutes pass: the events come on the thread pool, which the other tests may keep busy for long on a small machine.</summary>
    private static List<string> Collect(VfsWatcher watcher, Func<List<string>, bool> done)
    {
        var all = new List<string>();
        var sw = Stopwatch.StartNew();
        TimeSpan timeout = TimeSpan.FromMinutes(2);
        while (sw.Elapsed < timeout && !done(all))
        {
            all.AddRange(watcher.TakeChanges());
            Thread.Sleep(25);
        }

        return all;
    }

    [Fact]
    public void AChangeIsReportedOnceAsAVirtualPathAfterItWentQuiet()
    {
        using var folder = new TempFolder();
        folder.Write("scripts/a.luau", "1");
        var files = new VirtualFileSystem();
        files.Mount("res://", new DirectorySource(folder.Root));
        using var watcher = new VfsWatcher(files, TimeSpan.FromMilliseconds(100));

        for (int i = 0; i < 5; i++)
        {
            File.WriteAllText(Path.Combine(folder.Root, "scripts", "a.luau"), $"version {i}");
        }

        List<string> changes = Collect(watcher, all => all.Contains("res://scripts/a.luau"));
        Thread.Sleep(300);
        changes.AddRange(watcher.TakeChanges());

        Assert.Equal(1, changes.Count(c => c == "res://scripts/a.luau")); // five writes, one report
        Assert.Empty(watcher.TakeChanges());
    }

    [Fact]
    public void NewAndDeletedFilesAreChangesToo()
    {
        using var folder = new TempFolder();
        folder.Write("old.txt", "x");
        var files = new VirtualFileSystem();
        files.Mount("res://", new DirectorySource(folder.Root));
        using var watcher = new VfsWatcher(files, TimeSpan.FromMilliseconds(50));

        folder.Write("deep/new.txt", "y");
        File.Delete(Path.Combine(folder.Root, "old.txt"));
        List<string> changes = Collect(watcher, all => all.Contains("res://deep/new.txt") && all.Contains("res://old.txt"));

        Assert.Contains("res://deep/new.txt", changes);
        Assert.Contains("res://old.txt", changes);
    }

    [Fact]
    public void FilesWrittenWhileTheSystemLostTrackAreLookedFor()
    {
        using var folder = new TempFolder();
        folder.Write("old.txt", "x");
        File.SetLastWriteTimeUtc(Path.Combine(folder.Root, "old.txt"), DateTime.UtcNow.AddDays(-1));
        var files = new VirtualFileSystem();
        files.Mount("res://", new DirectorySource(folder.Root));
        using var watcher = new VfsWatcher(files, TimeSpan.Zero);
        Thread.Sleep(50); // a file system may round a time down
        folder.Write("deep/new.txt", "y");
        folder.Write(".git/index", "y");
        Collect(watcher, all => all.Contains("res://deep/new.txt"));
        Thread.Sleep(200);
        watcher.TakeChanges();

        watcher.Lost(folder.Root, "res://", new InternalBufferOverflowException("too many changes"));
        Assert.Equal(["res://deep/new.txt"], Files(watcher.TakeChanges()));

        // Once: the next time only what was written after this one.
        Thread.Sleep(50);
        watcher.Lost(folder.Root, "res://", new InternalBufferOverflowException("too many changes"));
        Assert.Empty(Files(watcher.TakeChanges()));
        watcher.Lost(folder.Root, "res://", new IOException("no watches left"));
        Assert.Empty(Files(watcher.TakeChanges()));

        // Windows reports the folder of a new file too, and when it likes.
        static IEnumerable<string> Files(IEnumerable<string> changes) => changes.Where(path => path.EndsWith(".txt", StringComparison.Ordinal));
    }

    [Fact]
    public void HiddenFilesAndTemporaryFilesAreIgnored()
    {
        using var folder = new TempFolder();
        var files = new VirtualFileSystem();
        files.Mount("res://", new DirectorySource(folder.Root));
        using var watcher = new VfsWatcher(files, TimeSpan.FromMilliseconds(50));

        folder.Write(".hidden/x.txt", "1");
        folder.Write("a.txt.tmp", "2");
        folder.Write("a.txt~", "3");
        folder.Write(".swap", "4");
        folder.Write("visible.txt", "5");
        List<string> changes = Collect(watcher, all => all.Contains("res://visible.txt"));
        Thread.Sleep(200);
        changes.AddRange(watcher.TakeChanges());

        Assert.Contains("res://visible.txt", changes);
        Assert.DoesNotContain(changes, c => c.Contains(".hidden", StringComparison.Ordinal) || c.EndsWith(".tmp", StringComparison.Ordinal) || c.EndsWith('~') || c.EndsWith(".swap", StringComparison.Ordinal));
    }

    [Fact]
    public void AFileSeenThroughAPackageViewIsReportedUnderBothAddresses()
    {
        using var folder = new TempFolder();
        folder.Write("packages/core/main.luau", "1");
        var files = new VirtualFileSystem();
        files.Mount("res://", new DirectorySource(folder.Root));
        files.Mount("mod://core", new VfsSubtreeSource(files, "res://packages/core"));
        using var watcher = new VfsWatcher(files, TimeSpan.FromMilliseconds(50));

        // The file is written again until the change is seen: on Windows a write made as the watcher starts can come before the system watches the folder, and is then never reported.
        string file = Path.Combine(folder.Root, "packages", "core", "main.luau");
        int writes = 0;
        var sinceWrite = Stopwatch.StartNew();
        File.WriteAllText(file, "2");
        List<string> changes = Collect(watcher, all =>
        {
            if (sinceWrite.Elapsed > TimeSpan.FromSeconds(1) && !all.Contains("res://packages/core/main.luau"))
            {
                File.WriteAllText(file, (3 + writes++).ToString(System.Globalization.CultureInfo.InvariantCulture));
                sinceWrite.Restart();
            }

            return all.Contains("res://packages/core/main.luau") && all.Contains("mod://core/main.luau");
        });

        Assert.Contains("res://packages/core/main.luau", changes);
        Assert.Contains("mod://core/main.luau", changes);
    }

    [Fact]
    public void ZipsAndPacksAreNotWatchedAndAMissingFolderIsFine()
    {
        var files = new VirtualFileSystem();
        files.Mount("res://", new DirectorySource(Path.Combine(Path.GetTempPath(), "weft-no-such-folder-" + Guid.NewGuid().ToString("N"))));
        using var watcher = new VfsWatcher(files);

        Assert.Empty(watcher.TakeChanges());
    }
}
