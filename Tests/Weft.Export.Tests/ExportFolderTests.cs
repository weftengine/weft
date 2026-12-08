using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace Weft.Export.Tests;

public class ExportFolderTests
{
    private const string Id = "0123456789abcdef0123456789abcdef";

    private static string Record(string body, string state = "finished", string id = Id, string version = "2") =>
        $"weft-export {version}\nid {id}\nengine 0.2.0\ntarget linux-x64\nstate {state}\n{body}end\n";

    [Fact]
    public void ARecordIsWrittenAndReadBack()
    {
        var record = new ExportRecord(ExportRecord.NewId(), "0.2.0", "linux-x64", finished: true,
            [new ExportEntry(ExportEntryKind.Folder, "data", -1), new ExportEntry(ExportEntryKind.File, "data/game.wpak", 12), new ExportEntry(ExportEntryKind.File, "a b.txt", 0)]);

        Assert.True(ExportRecord.TryParse(record.ToText(), out ExportRecord? read, out string? problem), problem);

        Assert.Equal(record.Id, read!.Id);
        Assert.Equal(32, read.Id.Length);
        Assert.True(read.IsFinished);
        Assert.Equal("0.2.0", read.Engine);
        Assert.Equal("linux-x64", read.Target);
        Assert.Equal(record.Entries.OrderBy(e => e.Path, StringComparer.Ordinal), read.Entries.OrderBy(e => e.Path, StringComparer.Ordinal));
    }

    [Fact]
    public void ARecordWithWindowsLineEndingsReads()
    {
        string text = Record("folder\tdata\nfile\t3\tdata/a.bin\n").Replace("\n", "\r\n", StringComparison.Ordinal);

        Assert.True(ExportRecord.TryParse(text, out ExportRecord? record, out string? problem), problem);
        Assert.Equal(2, record!.Entries.Count);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   \n")]
    [InlineData("unfinished\n")]
    [InlineData("Fixture Game 1.2.3 for linux-x64\n")]
    [InlineData("weft-export 1\nid 0123456789abcdef0123456789abcdef\nend\n")]                                   // another version of the format
    [InlineData("weft-export 99999999999999999999\n")]
    [InlineData("weft-export 2\n")]                                                                            // nothing after the header
    [InlineData("weft-export 2\nid XYZ\nengine 1\ntarget t\nstate finished\nend\n")]                          // an id that is not an id
    [InlineData("weft-export 2\nid 0123456789ABCDEF0123456789ABCDEF\nengine 1\ntarget t\nstate finished\nend\n")]   // upper case: not what the exporter writes
    [InlineData("weft-export 2\nid 0123456789abcdef0123456789abcdef\nengine 1\ntarget t\nstate maybe\nend\n")]
    [InlineData("weft-export 2\nid 0123456789abcdef0123456789abcdef\nengine 1\ntarget t\nstate finished\n")]    // cut short: no end
    [InlineData("weft-export 2\nid 0123456789abcdef0123456789abcdef\nengine 1\ntarget t\nstate finished\nend\nfile\t1\tx\n")]   // more after the end
    public void ATextThatIsNotARecordIsNotOne(string text)
    {
        Assert.False(ExportRecord.TryParse(text, out ExportRecord? record, out string? problem));
        Assert.Null(record);
        Assert.False(string.IsNullOrEmpty(problem));
    }

    [Theory]
    [InlineData("file\t1\t/etc/passwd\n")]                    // absolute
    [InlineData("file\t1\t../outside.txt\n")]                 // out of the folder
    [InlineData("folder\t..\n")]
    [InlineData("folder\t.\n")]
    [InlineData("folder\ta\nfile\t1\ta/../../x\n")]
    [InlineData("file\t1\ta//b\n")]                            // an empty part
    [InlineData("file\t1\ta\\b\n")]                            // a backslash would be a separator on Windows
    [InlineData("file\t1\tC:/Windows/x\n")]                    // a drive
    [InlineData("file\t1\tx:stream\n")]                        // a stream
    [InlineData("file\t1\t.weft-export\n")]                    // the record itself
    [InlineData("file\t1\t.WEFT-EXPORT\n")]
    [InlineData("file\t1\ta/\n")]                               // a trailing slash
    [InlineData("file\t1\tdata/x.bin\n")]                       // its folder is not listed
    [InlineData("file\t1\tx\nfile\t2\tX\n")]                    // twice (names that are one on a system that ignores case)
    [InlineData("file\tbig\tx\n")]                              // a size that is not a number
    [InlineData("file\t-5\tx\n")]                               // a size that cannot be
    [InlineData("file\t1\n")]                                   // a line without a path
    [InlineData("file\t1\tx\ty\n")]                             // a tab in the path
    [InlineData("symlink\t/etc\n")]                             // a kind that does not exist
    [InlineData("file\t1\ta\u0001b\n")]                         // a control character
    [InlineData("folder\t\n")]                                  // an empty path
    public void AHostileEntryMakesTheRecordUnreadable(string body)
    {
        Assert.False(ExportRecord.TryParse(Record(body), out _, out string? problem));
        Assert.False(string.IsNullOrEmpty(problem));
    }

    [Fact]
    public void ATooLongPathAndTooManyEntriesAreRefused()
    {
        Assert.False(ExportRecord.TryParse(Record("file\t1\t" + new string('a', ExportRecord.MaxPathLength + 1) + "\n"), out _, out _));
        Assert.False(ExportRecord.TryParse(Record(string.Concat(Enumerable.Range(0, ExportRecord.MaxEntries + 1).Select(i => $"file\t1\tf{i}\n"))), out _, out _));
        Assert.False(ExportRecord.TryParse(new string('x', ExportRecord.MaxBytes + 1), out _, out _));
    }

    private sealed class Folder : IDisposable
    {
        private readonly Scratch _scratch = new();

        public string Path => _scratch.Path("out");

        public string Write(string relative, string text) => _scratch.Write("out/" + relative, text);

        public bool Exists(string relative) => File.Exists(_scratch.Path("out/" + relative)) || Directory.Exists(_scratch.Path("out/" + relative));

        public void Marker(string text) => Write(GameExporter.MarkerFile, text);

        public Scratch Scratch => _scratch;

        public void Dispose() => _scratch.Dispose();
    }

    [Fact]
    public void AMissingOrEmptyFolderIsEmptyAndNothingIsCreated()
    {
        using var folder = new Folder();
        Assert.Equal(ExportFolderKind.Empty, ExportFolder.Inspect(folder.Path).Kind);
        Assert.False(Directory.Exists(folder.Path));

        Directory.CreateDirectory(folder.Path);
        Assert.Equal(ExportFolderKind.Empty, ExportFolder.Inspect(folder.Path).Kind);
        Assert.Equal(0, ExportFolder.Clear(folder.Path));
        Assert.True(Directory.Exists(folder.Path));
    }

    [Fact]
    public void AFileIsNotAFolder()
    {
        using var folder = new Folder();
        folder.Scratch.Write("out", "x");   // out is a file now

        ExportFolderState state = ExportFolder.Inspect(folder.Path);

        Assert.Equal(ExportFolderKind.Refused, state.Kind);
        Assert.Contains("is a file", state.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public void ANotEmptyFolderWithoutARecordIsRefusedAndNotTouched()
    {
        using var folder = new Folder();
        folder.Write("mine.txt", "mine");

        ExportFolderState state = ExportFolder.Inspect(folder.Path);

        Assert.Equal(ExportFolderKind.Refused, state.Kind);
        Assert.Contains("no " + GameExporter.MarkerFile, state.Problem, StringComparison.Ordinal);
        Assert.Throws<ExportException>(() => ExportFolder.Clear(folder.Path));
        Assert.True(folder.Exists("mine.txt"));
    }

    [Fact]
    public void AFolderOfJustARecordWithNothingListedIsAnEarlierExportAndIsCleared()
    {
        using var folder = new Folder();
        folder.Marker(Record(""));

        Assert.Equal(ExportFolderKind.Earlier, ExportFolder.Inspect(folder.Path).Kind);
        Assert.Equal(0, ExportFolder.Clear(folder.Path));

        Assert.False(folder.Exists(GameExporter.MarkerFile));
        Assert.True(Directory.Exists(folder.Path));
    }

    [Fact]
    public void TheEntriesOfTheRecordAreDeletedAndTheFolderItselfStays()
    {
        using var folder = new Folder();
        folder.Write("a.bin", "12345");
        folder.Write("data/game.wpak", "123");
        folder.Write("data/deep/x.bin", "1");
        folder.Marker(Record("folder\tdata\nfolder\tdata/deep\nfile\t5\ta.bin\nfile\t3\tdata/game.wpak\nfile\t-1\tdata/deep/x.bin\nfile\t-1\tnot-there.bin\n"));

        Assert.Equal(ExportFolderKind.Earlier, ExportFolder.Inspect(folder.Path).Kind);
        Assert.Equal(5, ExportFolder.Clear(folder.Path));   // 3 files and 2 folders; the file that is not there is not an error

        Assert.True(Directory.Exists(folder.Path));
        Assert.Empty(Directory.EnumerateFileSystemEntries(folder.Path));
    }

    [Fact]
    public void ADeleteOfAnUnfinishedRecordsPlannedButMissingFilesIsFine()
    {
        using var folder = new Folder();
        folder.Marker(Record("folder\tdata\nfile\t-1\tdata/game.wpak\n", state: "unfinished"));

        Assert.Equal(ExportFolderKind.Earlier, ExportFolder.Inspect(folder.Path).Kind);
        Assert.Equal(0, ExportFolder.Clear(folder.Path));
        Assert.Empty(Directory.EnumerateFileSystemEntries(folder.Path));
    }

    [Fact]
    public void ThingsTheRecordDoesNotListRefuseTheFolderAndAreNamed()
    {
        using var folder = new Folder();
        folder.Write("a.bin", "12345");
        folder.Write("mine/photo.jpg", "x");
        folder.Marker(Record("file\t5\ta.bin\n"));

        ExportFolderState state = ExportFolder.Inspect(folder.Path);

        Assert.Equal(ExportFolderKind.Refused, state.Kind);
        Assert.Contains("'mine'", state.Problem, StringComparison.Ordinal);
        Assert.Throws<ExportException>(() => ExportFolder.Clear(folder.Path));
        Assert.True(folder.Exists("a.bin"));
        Assert.True(folder.Exists("mine/photo.jpg"));
    }

    [Fact]
    public void AFolderWhereTheRecordHasAFileIsRefused()
    {
        using var folder = new Folder();
        folder.Write("a.bin/inner.txt", "mine");
        folder.Marker(Record("file\t5\ta.bin\n"));

        ExportFolderState state = ExportFolder.Inspect(folder.Path);

        Assert.Equal(ExportFolderKind.Refused, state.Kind);
        Assert.True(folder.Exists("a.bin/inner.txt"));
    }

    [Fact]
    public void AFileWhereTheRecordHasAFolderIsRefused()
    {
        using var folder = new Folder();
        folder.Write("data", "mine");
        folder.Marker(Record("folder\tdata\n"));

        Assert.Equal(ExportFolderKind.Refused, ExportFolder.Inspect(folder.Path).Kind);
        Assert.True(folder.Exists("data"));
    }

    [Fact]
    public void ManyForeignThingsAreReportedFewAtATime()
    {
        using var folder = new Folder();
        for (int i = 0; i < 20; i++)
        {
            folder.Write($"mine/{i:00}.txt", "x");
            folder.Write($"mine{i:00}.txt", "x");
        }

        folder.Marker(Record(""));

        ExportFolderState state = ExportFolder.Inspect(folder.Path);

        Assert.Equal(ExportFolderKind.Refused, state.Kind);
        Assert.Contains("and more", state.Problem, StringComparison.Ordinal);
        Assert.True(state.Problem!.Length < 600);
    }

    [Fact]
    public void ARecordThatIsAFolderOrTooBigOrNotUtf8IsRefused()
    {
        using var folder = new Folder();
        folder.Write("mine.txt", "mine");
        Directory.CreateDirectory(Path.Combine(folder.Path, GameExporter.MarkerFile));
        Assert.Equal(ExportFolderKind.Refused, ExportFolder.Inspect(folder.Path).Kind);
        Directory.Delete(Path.Combine(folder.Path, GameExporter.MarkerFile));

        folder.Marker(new string('x', ExportRecord.MaxBytes + 1));
        Assert.Equal(ExportFolderKind.Refused, ExportFolder.Inspect(folder.Path).Kind);

        File.WriteAllBytes(Path.Combine(folder.Path, GameExporter.MarkerFile), [0xFF, 0xFE, 0x00, 0x80, 0xC0]);
        Assert.Equal(ExportFolderKind.Refused, ExportFolder.Inspect(folder.Path).Kind);

        Assert.True(folder.Exists("mine.txt"));
    }

    [Fact]
    public void ARecordWithAnAbsolutePathCannotMakeTheClearingLeaveTheFolder()
    {
        using var folder = new Folder();
        string outside = folder.Scratch.Write("outside.txt", "not the export's");
        folder.Write("mine.txt", "mine");
        folder.Marker(Record($"file\t-1\t{outside}\nfile\t-1\t../outside.txt\n"));

        Assert.Equal(ExportFolderKind.Refused, ExportFolder.Inspect(folder.Path).Kind);
        Assert.Throws<ExportException>(() => ExportFolder.Clear(folder.Path));

        Assert.True(File.Exists(outside));
        Assert.True(folder.Exists("mine.txt"));
    }

    [Fact]
    public void ALinkToAFolderIsNotFollowedWhenItIsListedAsAFolder()
    {
        using var folder = new Folder();
        folder.Scratch.Write("outside/keep.txt", "not the export's");
        Directory.CreateDirectory(folder.Path);
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(folder.Path, "data"), folder.Scratch.Path("outside"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip("This system does not let the test make a symbolic link.");
        }

        folder.Marker(Record("folder\tdata\nfile\t-1\tdata/keep.txt\n"));   // a record that lists what is behind the link

        ExportFolderState state = ExportFolder.Inspect(folder.Path);

        Assert.Equal(ExportFolderKind.Refused, state.Kind);
        Assert.Contains("link", state.Problem, StringComparison.Ordinal);
        Assert.Throws<ExportException>(() => ExportFolder.Clear(folder.Path));
        Assert.True(File.Exists(folder.Scratch.Path("outside/keep.txt")));
    }

    [Fact]
    public void ADeletionLooksAgainAndFollowsNoLinkEvenWhenTheRecordWasRight()
    {
        // The clearing inspects first and then deletes entry by entry: what is checked between the two (a link put where a folder was) is checked again at each deletion.
        using var folder = new Folder();
        folder.Scratch.Write("outside/keep.txt", "not the export's");
        folder.Scratch.Write("outside/sub/keep.txt", "not the export's");
        Directory.CreateDirectory(folder.Path);
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(folder.Path, "data"), folder.Scratch.Path("outside"));
            File.CreateSymbolicLink(Path.Combine(folder.Path, "shortcut.txt"), folder.Scratch.Path("outside/keep.txt"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip("This system does not let the test make a symbolic link.");
        }

        string root = Path.GetFullPath(folder.Path);
        Assert.Throws<ExportException>(() => ExportFolder.DeleteEntry(root, new ExportEntry(ExportEntryKind.File, "data/keep.txt", -1), folder: false));   // below a link
        Assert.Throws<ExportException>(() => ExportFolder.DeleteEntry(root, new ExportEntry(ExportEntryKind.Folder, "data/sub", -1), folder: true));
        Assert.Throws<ExportException>(() => ExportFolder.DeleteEntry(root, new ExportEntry(ExportEntryKind.Folder, "data", -1), folder: true));          // the link itself, as a folder
        Assert.Throws<ExportException>(() => ExportFolder.DeleteEntry(root, new ExportEntry(ExportEntryKind.File, "shortcut.txt", -1), folder: false));    // a link to a file
        Assert.Throws<ExportException>(() => ExportFolder.DeleteEntry(root, new ExportEntry(ExportEntryKind.File, "../outside/keep.txt", -1), folder: false));   // outside
        Assert.Throws<ExportException>(() => ExportFolder.DeleteEntry(root, new ExportEntry(ExportEntryKind.File, "data", -1), folder: false));

        Assert.True(File.Exists(folder.Scratch.Path("outside/keep.txt")));
        Assert.True(File.Exists(folder.Scratch.Path("outside/sub/keep.txt")));
        Assert.True(folder.Exists("shortcut.txt"));
    }

    [Fact]
    public void ADeletionOfAFolderThatGotSomethingNewLeavesItAndSaysSo()
    {
        using var folder = new Folder();
        folder.Write("data/mine.txt", "put there after the inspection");
        string root = Path.GetFullPath(folder.Path);

        Assert.Throws<ExportException>(() => ExportFolder.DeleteEntry(root, new ExportEntry(ExportEntryKind.Folder, "data", -1), folder: true));

        Assert.True(folder.Exists("data/mine.txt"));
    }

    [Fact]
    public void TheRealPathResolvesLinksAndKeepsWhatDoesNotExist()
    {
        using var folder = new Folder();
        Directory.CreateDirectory(folder.Scratch.Path("real"));
        try
        {
            Directory.CreateSymbolicLink(folder.Scratch.Path("link"), folder.Scratch.Path("real"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip("This system does not let the test make a symbolic link.");
        }

        string resolved = ExportFolder.RealPath(Path.Combine(folder.Scratch.Path("link"), "not", "yet"));

        // The temp folder itself may sit behind a link (/var is a link to /private/var on macOS): the expected path is the real one too.
        string expectedRoot = ExportFolder.RealPath(Path.GetFullPath(folder.Scratch.Path("real")));
        Assert.Equal(Path.Combine(expectedRoot, "not", "yet"), resolved);
    }

    [Fact]
    public void AnEngineWithAnotherRecordVersionDoesNotReadTheRecordOfThisOne()
    {
        Assert.False(ExportRecord.TryParse(Record("", version: "3"), out _, out string? problem));
        Assert.Contains("version 3", problem, StringComparison.Ordinal);
        Assert.Contains("version " + ExportRecord.Version, problem, StringComparison.Ordinal);
    }
}
