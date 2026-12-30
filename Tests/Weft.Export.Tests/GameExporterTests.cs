using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Weft.Content;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Content.Packages;
using Weft.Content.Packs;
using Xunit;

namespace Weft.Export.Tests;

public class GameExporterTests
{
    private const string Hex = "000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f";

    private const string GameXml = """
        <Game name="Fixture Game" organization="Test Studio" version="1.2.3" executable="FixtureGame" identifier="org.test.fixturegame" steamAppId="480">
          <Icon path="icon.png"/>
          <Window width="800" height="600"/>
        </Game>
        """;

    /// <summary>Takes <c>.dat</c> files and makes their text in capitals, so that the import has something to do without any native library.</summary>
    private sealed class DatImporter : IAssetImporter
    {
        public string Name => "dat";

        public IReadOnlyList<string> Extensions { get; } = [".dat"];

        public string Fingerprint => "1";

        public ImportResult? Import(ImportContext context) => new(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(context.Bytes).ToUpperInvariant()), ".up");
    }

    /// <summary>A game folder, a fake runtime for a target, and an output folder, in a scratch folder.</summary>
    private sealed class Setup : IDisposable
    {
        private readonly Scratch _scratch = new();

        public Setup(ExportTarget? runtimeOf = null)
        {
            _scratch.Write("game/game.wgam", GameXml);
            _scratch.Write("game/icon.png", Png.Encode(256, 256, new byte[256 * 256 * 4]));
            _scratch.Write("game/packages/core/mod.wmod", "<Mod id=\"core\" version=\"1.0.0\"/>");
            _scratch.Write("game/packages/core/main.luau", "print('hi')");
            _scratch.Write("game/models/a.dat", "one");
            _scratch.Write("game/dev_mods/dev/mod.wmod", "<Mod id=\"dev\" version=\"1.0.0\"/>");
            _scratch.Write("game/data/stale.wpak", "an old pack of the development folder");
            _scratch.Write("game/steam_appid.txt", "480");
            _scratch.Write("game/.git/config", "left out");
            Runtime = FakeRuntime.Make(_scratch, runtimeOf ?? new ExportTarget("linux", "x64"));
        }

        public string Game => _scratch.Path("game");

        public string Out => _scratch.Path("out");

        public string Runtime { get; }

        public Scratch Scratch => _scratch;

        public ExportOptions Options(ExportTarget target, bool cooked = false, PackKey? key = null, string? runtime = null) => new()
        {
            GameFolder = Game,
            OutputFolder = Out,
            Target = target,
            RuntimeDirectory = runtime ?? Runtime,
            Cooked = cooked,
            Key = key,
            Importers = [new DatImporter()],
        };

        /// <summary>The paths in the pack of an export.</summary>
        public static List<string> PackedFiles(string pack, PackKey? key)
        {
            using PackSource source = PackSource.Open(pack, key);
            var files = new VirtualFileSystem();
            files.Mount("res://", source);
            return [.. files.EnumerateFiles("res://", recursive: true).Select(p => p["res://".Length..]).Order(StringComparer.Ordinal)];
        }

        public void Dispose() => _scratch.Dispose();
    }

    public static TheoryData<string> Targets => new("linux-x64", "win-x64", "osx-arm64", "osx-x64");

    [Theory]
    [MemberData(nameof(Targets))]
    public void TheLayoutIsRightForEachTarget(string rid)
    {
        Assert.True(ExportTarget.TryParse(rid, out ExportTarget target, out _));
        using var setup = new Setup(target);

        ExportResult result = GameExporter.Export(setup.Options(target));

        string exeDirectory = target.Os == "osx" ? Path.Combine(setup.Out, "Fixture Game.app", "Contents", "MacOS") : setup.Out;
        string root = target.Os == "osx" ? Path.Combine(setup.Out, "Fixture Game.app", "Contents", "Resources") : setup.Out;
        string exe = Path.Combine(exeDirectory, target.Os == "win" ? "FixtureGame.exe" : "FixtureGame");
        string library = target.Os == "win" ? "flecs.dll" : target.Os == "osx" ? "libflecs.dylib" : "libflecs.so";

        Assert.Equal(exe, result.Executable);
        Assert.Equal(root, result.GameRoot);
        Assert.True(File.Exists(exe));
        Assert.True(File.Exists(Path.Combine(exeDirectory, library)));
        Assert.True(File.Exists(Path.Combine(root, "Shaders", "imported", "x.spv")));
        Assert.True(File.Exists(Path.Combine(root, "game.wgam")));
        Assert.True(File.Exists(Path.Combine(root, "data", "game.wpak")));
        Assert.True(File.Exists(Path.Combine(setup.Out, GameExporter.MarkerFile)));
        Assert.Contains(Path.GetRelativePath(setup.Out, exe).Replace('\\', '/'), result.Files);
        Assert.DoesNotContain(GameExporter.MarkerFile, result.Files);
        Assert.Equal(target, RuntimeFolder.Detect(exe));

        // The exported game.wgam is the game's, read by the runtime from beside the program (the icon is in the executable or the bundle, except on Linux where the step writes icon.png).
        GameManifest exported = GameManifest.Load(root, out IReadOnlyList<string> problems)!;
        Assert.Empty(problems);
        Assert.Equal(("Fixture Game", "Test Studio", "1.2.3", "FixtureGame", 480u, 800, 600), (exported.Name, exported.Organization, exported.Version.ToString(), exported.Executable, exported.SteamAppId, exported.Window.Width, exported.Window.Height));
        Assert.Equal(target.Os == "linux" ? "icon.png" : null, exported.Icon);
    }

    [Fact]
    public void ACancelledExportStopsBetweenStepsAndTheFolderCanBeExportedOverAgain()
    {
        using var setup = new Setup();
        var target = new ExportTarget("linux", "x64");
        using var cancel = new System.Threading.CancellationTokenSource();
        string before = FakeRuntime.Fingerprint(setup.Game);

        // Cancelled when the first line is told: the next step is not started.
        Assert.Throws<OperationCanceledException>(() => GameExporter.Export(setup.Options(target) with { Cancellation = cancel.Token }, _ => cancel.Cancel()));

        Assert.False(File.Exists(Path.Combine(setup.Out, "FixtureGame")));   // the runtime was not copied
        Assert.True(ExportRecord.TryParse(File.ReadAllText(Path.Combine(setup.Out, GameExporter.MarkerFile)), out ExportRecord? record, out string? problem), problem);
        Assert.False(record!.IsFinished);
        Assert.Equal(before, FakeRuntime.Fingerprint(setup.Game));          // the game was not touched

        // What is left is marked as unfinished, so the next export replaces it.
        ExportResult result = GameExporter.Export(setup.Options(target));
        Assert.Contains("FixtureGame", result.Files);
    }

    [Fact]
    public void AnExportCancelledAfterItCopiedTheRuntimeLeavesARecordOfExactlyWhatItWrote()
    {
        using var setup = new Setup();
        var target = new ExportTarget("linux", "x64");
        using var cancel = new System.Threading.CancellationTokenSource();

        Assert.Throws<OperationCanceledException>(() => GameExporter.Export(setup.Options(target) with { Cancellation = cancel.Token }, line =>
        {
            if (line.StartsWith("Copied ", StringComparison.Ordinal))
            {
                cancel.Cancel();
            }
        }));

        Assert.True(File.Exists(Path.Combine(setup.Out, "FixtureGame")));   // the runtime was copied
        Assert.True(ExportRecord.TryParse(File.ReadAllText(Path.Combine(setup.Out, GameExporter.MarkerFile)), out ExportRecord? record, out string? problem), problem);
        Assert.False(record!.IsFinished);
        Assert.Contains(record.Entries, e => e.Path == "FixtureGame" && e.Size == new FileInfo(Path.Combine(setup.Out, "FixtureGame")).Length);
        setup.Scratch.Write("out/mine.txt", "added by the person after the cancel");
        Assert.Throws<ExportException>(() => GameExporter.Export(setup.Options(target)));   // that file is not in the record: the folder is refused, and nothing is deleted
        Assert.True(File.Exists(Path.Combine(setup.Out, "FixtureGame")));
        File.Delete(Path.Combine(setup.Out, "mine.txt"));

        Assert.Contains("FixtureGame", GameExporter.Export(setup.Options(target)).Files);   // as it was left, it is replaced
    }

    [Fact]
    public void AnExportThatFailsLeavesAnUnfinishedRecordThatTheNextExportReplaces()
    {
        using var setup = new Setup();
        var target = new ExportTarget("linux", "x64");
        Assert.Throws<ExportException>(() => GameExporter.Export(setup.Options(target), line =>
        {
            if (line.StartsWith("Copied ", StringComparison.Ordinal))
            {
                throw new IOException("the disk is full");
            }
        }));
        Assert.True(ExportRecord.TryParse(File.ReadAllText(Path.Combine(setup.Out, GameExporter.MarkerFile)), out ExportRecord? record, out _));
        Assert.False(record!.IsFinished);

        Assert.Contains("FixtureGame", GameExporter.Export(setup.Options(target)).Files);
    }

    [Fact]
    public void TheExecutableIsRenamedAndDebugFilesAreLeftOut()
    {
        using var setup = new Setup();

        ExportResult result = GameExporter.Export(setup.Options(new ExportTarget("linux", "x64")));

        // No Weft.Runtime, pdb, dbg, lib, slang library or source, steam_appid.txt, or the runtime folder's own game.wgam and data.
        // On Linux the step adds the icon and the desktop entry.
        Assert.Equal(["FixtureGame", "Shaders/imported/x.spv", "data/game.wpak", "game.wgam", "icon.png", "libflecs.so", "org.test.fixturegame.desktop"], result.Files);
        Assert.Equal(FakeRuntime.Executable(new ExportTarget("linux", "x64")), File.ReadAllBytes(result.Executable)); // with no key the program is copied as it is
        Assert.Equal("<Game/>", File.ReadAllText(Path.Combine(setup.Runtime, "game.wgam"))); // the runtime folder itself is not touched
    }

    [Fact]
    public void DevModsGameXmlAndDataAreNotPacked()
    {
        using var setup = new Setup();

        ExportResult result = GameExporter.Export(setup.Options(new ExportTarget("linux", "x64")));

        // The icon is a file of the game too: a menu may show res://icon.png, whatever the export makes of it for the system.
        Assert.Equal(["icon.png", "models/a.dat", "packages/core/main.luau", "packages/core/mod.wmod"], Setup.PackedFiles(Path.Combine(result.GameRoot, "data", "game.wpak"), null));
    }

    [Fact]
    public void ACookedExportPacksTheArtifactsInsteadOfTheSources()
    {
        using var setup = new Setup();

        ExportResult result = GameExporter.Export(setup.Options(new ExportTarget("linux", "x64"), cooked: true));

        List<string> packed = Setup.PackedFiles(Path.Combine(result.GameRoot, "data", "game.wpak"), null);
        Assert.DoesNotContain("models/a.dat", packed);
        Assert.Contains(packed, p => p.StartsWith("imported/", StringComparison.Ordinal) && p.EndsWith(".up", StringComparison.Ordinal));
        Assert.Contains("imported/index.xml", packed);
        Assert.Contains("packages/core/main.luau", packed);
        Assert.Contains("icon.png", packed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheGameFolderIsNotWrittenTo(bool cooked)
    {
        using var setup = new Setup();
        string before = FakeRuntime.Fingerprint(setup.Game);

        GameExporter.Export(setup.Options(new ExportTarget("linux", "x64"), cooked));

        Assert.Equal(before, FakeRuntime.Fingerprint(setup.Game));
        Assert.False(Directory.Exists(Path.Combine(setup.Game, "imported")));
    }

    [Fact]
    public void ACookedExportOfAGameWithNothingToImportStillWorks()
    {
        using var setup = new Setup();
        File.Delete(Path.Combine(setup.Game, "models", "a.dat"));

        ExportResult result = GameExporter.Export(setup.Options(new ExportTarget("linux", "x64"), cooked: true));

        Assert.Equal(["icon.png", "packages/core/main.luau", "packages/core/mod.wmod"], Setup.PackedFiles(Path.Combine(result.GameRoot, "data", "game.wpak"), null).Where(p => !p.StartsWith("imported/", StringComparison.Ordinal)));
    }

    [Fact]
    public void WithAKeyThePacksAreEncryptedAndTheExecutableHoldsTheKey()
    {
        using var setup = new Setup();
        PackKey key = PackKey.Parse(Hex);

        ExportResult result = GameExporter.Export(setup.Options(new ExportTarget("linux", "x64"), key: key));

        string pack = Path.Combine(result.GameRoot, "data", "game.wpak");
        Assert.NotEqual("WPAK", Encoding.ASCII.GetString(File.ReadAllBytes(pack), 0, 4));
        Assert.Contains("packages/core/main.luau", Setup.PackedFiles(pack, key));
        byte[] exe = File.ReadAllBytes(result.Executable);
        PackKey? embedded = PackKeySlot.Decode(exe.AsSpan(FakeRuntime.SlotOffset(exe), 68));
        Assert.Equal(key.Bytes.ToArray(), embedded!.Bytes.ToArray());
        Assert.DoesNotContain(result.Warnings, w => w.Contains("not encrypted", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AWindowsExportHasTheIconTheVersionAndTheKey(bool console)
    {
        var windows = new ExportTarget("win", "x64");
        using var setup = new Setup(windows);
        PackKey key = PackKey.Parse(Hex);

        ExportResult result = GameExporter.Export(setup.Options(windows, key: key) with { Console = console });

        byte[] exe = File.ReadAllBytes(result.Executable);
        using var reader = new System.Reflection.PortableExecutable.PEReader(new MemoryStream(exe));
        Assert.Equal(console ? System.Reflection.PortableExecutable.Subsystem.WindowsCui : System.Reflection.PortableExecutable.Subsystem.WindowsGui, reader.PEHeaders.PEHeader!.Subsystem);
        List<TestResource> resources = TestResources.Read(exe);
        Assert.Equal(7, resources.Count(r => r.Type == "#3"));
        Assert.Single(resources, r => r.Type == "#14");
        Assert.Contains("Fixture Game", Encoding.Unicode.GetString(resources.Single(r => r.Type == "#16").Data), StringComparison.Ordinal);
        Assert.Contains(resources, r => r.Type == "#24"); // the runtime's manifest

        // The key is in the file once, and decodes.
        PackKey? embedded = PackKeySlot.Decode(exe.AsSpan(FakeRuntime.SlotOffset(exe), 68));
        Assert.Equal(key.Bytes.ToArray(), embedded!.Bytes.ToArray());
        Assert.Equal(-1, exe.AsSpan(FakeRuntime.SlotOffset(exe) + 1).IndexOf(PackKeySlot.Template[..16]));
        Assert.Null(GameManifest.Load(result.GameRoot, out _)!.Icon); // the icon is in the executable
    }

    [Fact]
    public void WithoutAKeyThePacksArePlainAndTheSlotIsEmptyWithAWarning()
    {
        using var setup = new Setup();

        ExportResult result = GameExporter.Export(setup.Options(new ExportTarget("linux", "x64")));

        Assert.Equal("WPAK", Encoding.ASCII.GetString(File.ReadAllBytes(Path.Combine(result.GameRoot, "data", "game.wpak")), 0, 4));
        byte[] exe = File.ReadAllBytes(result.Executable);
        Assert.Null(PackKeySlot.Decode(exe.AsSpan(FakeRuntime.SlotOffset(exe), 68)));
        Assert.Contains(result.Warnings, w => w.Contains("not encrypted", StringComparison.Ordinal));
    }

    [Fact]
    public void AnOutputFolderThatIsNotAnExportIsNotCleared()
    {
        using var setup = new Setup();
        setup.Scratch.Write("out/precious.txt", "mine");

        string message = Assert.Throws<ExportException>(() => GameExporter.Export(setup.Options(new ExportTarget("linux", "x64")))).Message;

        Assert.Contains("not empty", message, StringComparison.Ordinal);
        Assert.Equal("mine", File.ReadAllText(Path.Combine(setup.Out, "precious.txt")));
    }

    [Fact]
    public void AnEarlierExportIsReplacedExactlyAndNothingOfItsRecordIsLeft()
    {
        using var setup = new Setup();
        ExportTarget target = new("linux", "x64");
        ExportResult first = GameExporter.Export(setup.Options(target));
        setup.Scratch.Write("game/models/b.dat", "two");   // the second export is not the first: a file more in the pack

        ExportResult again = GameExporter.Export(setup.Options(target));

        Assert.Equal(first.Files, again.Files);
        Assert.True(File.Exists(again.Executable));
        Assert.Contains("models/b.dat", Setup.PackedFiles(Path.Combine(again.GameRoot, "data", "game.wpak"), null));
        Assert.True(ExportRecord.TryParse(File.ReadAllText(Path.Combine(setup.Out, GameExporter.MarkerFile)), out ExportRecord? record, out string? problem), problem);
        Assert.True(record!.IsFinished);
        Assert.Equal(Weft.Core.EngineVersion.Text, record.Engine);
        Assert.Equal("linux-x64", record.Target);
        Assert.Equal(again.Files.Order(StringComparer.Ordinal), record.Entries.Where(e => e.Kind == ExportEntryKind.File).Select(e => e.Path).Order(StringComparer.Ordinal));
        Assert.All(record.Entries.Where(e => e.Kind == ExportEntryKind.File), e => Assert.Equal(new FileInfo(Path.Combine(setup.Out, e.Path)).Length, e.Size));
    }

    [Fact]
    public void AFileOfTheirsInAnEarlierExportRefusesTheReplacementAndDeletesNothing()
    {
        using var setup = new Setup();
        ExportTarget target = new("linux", "x64");
        ExportResult first = GameExporter.Export(setup.Options(target));
        setup.Scratch.Write("out/leftover.txt", "from the person");
        setup.Scratch.Write("out/extra/deep.txt", "from the person");

        string message = Assert.Throws<ExportException>(() => GameExporter.Export(setup.Options(target))).Message;

        Assert.Contains("leftover.txt", message, StringComparison.Ordinal);
        Assert.Equal("from the person", File.ReadAllText(Path.Combine(setup.Out, "leftover.txt")));
        Assert.Equal("from the person", File.ReadAllText(Path.Combine(setup.Out, "extra", "deep.txt")));
        Assert.All(first.Files, f => Assert.True(File.Exists(Path.Combine(setup.Out, f)), f));   // not one file of the export was deleted either
    }

    [Theory]
    [InlineData("")]
    [InlineData("unfinished\n")]
    [InlineData("Fixture Game 1.2.3 for linux-x64\n")]   // what version 1 of the marker said: it is not a record
    [InlineData("a marker that somebody else made")]
    public void AMarkerThatIsNotARecordDoesNotAuthoriseDeletingAnything(string marker)
    {
        using var setup = new Setup();
        setup.Scratch.Write("out/" + GameExporter.MarkerFile, marker);
        setup.Scratch.Write("out/photos/holiday.jpg", "mine");
        setup.Scratch.Write("out/notes.txt", "mine");

        string message = Assert.Throws<ExportException>(() => GameExporter.Export(setup.Options(new ExportTarget("linux", "x64")))).Message;

        Assert.Contains("not the record of an earlier export", message, StringComparison.Ordinal);
        Assert.Equal("mine", File.ReadAllText(Path.Combine(setup.Out, "photos", "holiday.jpg")));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(setup.Out, "notes.txt")));
        Assert.Equal(marker, File.ReadAllText(Path.Combine(setup.Out, GameExporter.MarkerFile)));
    }

    [Fact]
    public void ARecordCopiedIntoAFolderOfPersonalFilesDoesNotAuthoriseWipingIt()
    {
        using var setup = new Setup();
        ExportTarget target = new("linux", "x64");
        GameExporter.Export(setup.Options(target));
        string record = File.ReadAllText(Path.Combine(setup.Out, GameExporter.MarkerFile));
        Assert.True(Directory.Exists(setup.Scratch.Path("elsewhere")) == false);
        setup.Scratch.Write("elsewhere/" + GameExporter.MarkerFile, record);
        setup.Scratch.Write("elsewhere/thesis.txt", "years of work");
        setup.Scratch.Write("elsewhere/FixtureGame", "my own file that has the name of the export's executable");   // listed by the record, but not the file it recorded

        string message = Assert.Throws<ExportException>(() => GameExporter.Export(setup.Options(target) with { OutputFolder = setup.Scratch.Path("elsewhere") })).Message;

        Assert.Contains("thesis.txt", message, StringComparison.Ordinal);
        Assert.Equal("years of work", File.ReadAllText(setup.Scratch.Path("elsewhere/thesis.txt")));
        Assert.Equal("my own file that has the name of the export's executable", File.ReadAllText(setup.Scratch.Path("elsewhere/FixtureGame")));
    }

    [Fact]
    public void ARecordedFileThatChangedIsNotDeleted()
    {
        using var setup = new Setup();
        ExportTarget target = new("linux", "x64");
        GameExporter.Export(setup.Options(target));
        File.WriteAllText(Path.Combine(setup.Out, "libflecs.so"), "the person put something else here, of another size");

        string message = Assert.Throws<ExportException>(() => GameExporter.Export(setup.Options(target))).Message;

        Assert.Contains("libflecs.so", message, StringComparison.Ordinal);
        Assert.Contains("changed since", message, StringComparison.Ordinal);
        Assert.Equal("the person put something else here, of another size", File.ReadAllText(Path.Combine(setup.Out, "libflecs.so")));
    }

    [Fact]
    public void ALinkInAnEarlierExportIsNeitherFollowedNorDeleted()
    {
        using var setup = new Setup();
        ExportTarget target = new("linux", "x64");
        GameExporter.Export(setup.Options(target));
        setup.Scratch.Write("outside/keep.txt", "not the export's");
        setup.Scratch.Write("outside/game.wpak", "not the export's either");
        string link = Path.Combine(setup.Out, "data");
        Directory.Delete(link, recursive: true);                              // the folder the record lists is replaced by a link to a folder outside
        if (!TryLinkFolder(link, setup.Scratch.Path("outside")))
        {
            Assert.Skip("This system does not let the test make a symbolic link.");
        }

        string message = Assert.Throws<ExportException>(() => GameExporter.Export(setup.Options(target))).Message;

        Assert.Contains("link", message, StringComparison.Ordinal);
        Assert.Equal("not the export's", File.ReadAllText(setup.Scratch.Path("outside/keep.txt")));
        Assert.Equal("not the export's either", File.ReadAllText(setup.Scratch.Path("outside/game.wpak")));
        Assert.True(File.Exists(Path.Combine(setup.Out, "FixtureGame")));     // nothing was deleted: the check comes before the first deletion
    }

    [Fact]
    public void AFileLinkInAnEarlierExportIsNotFollowedEither()
    {
        using var setup = new Setup();
        ExportTarget target = new("linux", "x64");
        GameExporter.Export(setup.Options(target));
        setup.Scratch.Write("outside/precious.txt", "mine");
        try
        {
            File.CreateSymbolicLink(Path.Combine(setup.Out, "shortcut.txt"), setup.Scratch.Path("outside/precious.txt"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip("This system does not let the test make a symbolic link.");
        }

        Assert.Throws<ExportException>(() => GameExporter.Export(setup.Options(target)));

        Assert.Equal("mine", File.ReadAllText(setup.Scratch.Path("outside/precious.txt")));
    }

    [Fact]
    public void ALinkAsTheRecordIsNotRead()
    {
        using var setup = new Setup();
        setup.Scratch.Write("out/mine.txt", "mine");
        string real = setup.Scratch.Write("other/record", "weft-export 2\nid 00000000000000000000000000000000\nengine 1\ntarget linux-x64\nstate finished\nfile\t4\tmine.txt\nend\n");
        try
        {
            File.CreateSymbolicLink(Path.Combine(setup.Out, GameExporter.MarkerFile), real);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip("This system does not let the test make a symbolic link.");
        }

        Assert.Throws<ExportException>(() => GameExporter.Export(setup.Options(new ExportTarget("linux", "x64"))));

        Assert.Equal("mine", File.ReadAllText(Path.Combine(setup.Out, "mine.txt")));
    }

    [Fact]
    public void ARecordedFileThatIsReadOnlyIsReplaced()
    {
        using var setup = new Setup();
        ExportTarget target = new("linux", "x64");
        GameExporter.Export(setup.Options(target));
        File.SetAttributes(Path.Combine(setup.Out, "libflecs.so"), FileAttributes.ReadOnly);   // Windows refuses to delete such a file

        ExportResult again = GameExporter.Export(setup.Options(target));

        Assert.Contains("libflecs.so", again.Files);
    }

    [Fact]
    public void AnOutputFolderThatReachesTheGameFolderThroughALinkIsRefused()
    {
        using var setup = new Setup();
        string around = setup.Scratch.Path("around");   // a link that goes to the folder that holds the game, and an output inside it: the lexical paths are not one inside the other
        if (!TryLinkFolder(around, setup.Scratch.Root))
        {
            Assert.Skip("This system does not let the test make a symbolic link.");
        }

        ExportOptions options = setup.Options(new ExportTarget("linux", "x64")) with { OutputFolder = Path.Combine(around, "game", "build") };

        Assert.Contains("inside the game folder", Assert.Throws<ExportException>(() => GameExporter.Export(options)).Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(setup.Game, "build")));
    }

    private static bool TryLinkFolder(string link, string target)
    {
        try
        {
            Directory.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return false;
        }
    }

    [Fact]
    public void TheOutputAndTheGameMustNotContainEachOther()
    {
        using var setup = new Setup();
        ExportTarget target = new("linux", "x64");

        ExportOptions inside = setup.Options(target) with { OutputFolder = Path.Combine(setup.Game, "build") };
        Assert.Contains("inside the game folder", Assert.Throws<ExportException>(() => GameExporter.Export(inside)).Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(setup.Game, "build")));

        ExportOptions around = setup.Options(target) with { OutputFolder = setup.Scratch.Root };
        Assert.Contains("inside the output folder", Assert.Throws<ExportException>(() => GameExporter.Export(around)).Message, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(setup.Game, "game.wgam")));
    }

    [Fact]
    public void AGameWithoutGameXmlCannotBeExported()
    {
        using var setup = new Setup();
        File.Delete(Path.Combine(setup.Game, "game.wgam"));

        Assert.Contains("has no game.wgam", Assert.Throws<ExportException>(() => GameExporter.Export(setup.Options(new ExportTarget("linux", "x64")))).Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(setup.Out));
    }

    [Fact]
    public void AGameForAnotherEngineIsNotExportedAndOneForThisEngineIs()
    {
        using var setup = new Setup();
        ExportTarget target = new("linux", "x64");
        string xml = File.ReadAllText(Path.Combine(setup.Game, "game.wgam"));
        setup.Scratch.Write("game/game.wgam", xml.Replace("<Game ", "<Game engine=\"&gt;=99.0\" ", StringComparison.Ordinal));

        string message = Assert.Throws<ExportException>(() => GameExporter.Export(setup.Options(target))).Message;

        Assert.Contains("needs the engine >=99.0", message, StringComparison.Ordinal);
        Assert.Contains("this is Weft " + Weft.Core.EngineVersion.Text, message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(setup.Out));

        setup.Scratch.Write("game/game.wgam", xml.Replace("<Game ", "<Game engine=\"&gt;=0.1\" ", StringComparison.Ordinal));
        ExportResult result = GameExporter.Export(setup.Options(target));
        Assert.Contains("engine=\"&gt;=0.1\"", File.ReadAllText(Path.Combine(result.GameRoot, "game.wgam")), StringComparison.Ordinal);
    }

    [Fact]
    public void ABrokenGameXmlIsReportedWithItsProblems()
    {
        using var setup = new Setup();
        setup.Scratch.Write("game/game.wgam", "<Game name=\"No version\" organization=\"Test\"/>");

        string message = Assert.Throws<ExportException>(() => GameExporter.Export(setup.Options(new ExportTarget("linux", "x64")))).Message;

        Assert.Contains("game.wgam", message, StringComparison.Ordinal);
        Assert.Contains("version", message, StringComparison.Ordinal);
    }

    [Fact]
    public void ARuntimeOfAnotherTargetStopsTheExportBeforeAnythingIsWritten()
    {
        using var setup = new Setup();

        Assert.Contains("holds a linux-x64 runtime", Assert.Throws<ExportException>(() => GameExporter.Export(setup.Options(new ExportTarget("win", "x64")))).Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(setup.Out));
    }

    [Fact]
    public void AMissingIconIsAWarning()
    {
        using var setup = new Setup();
        File.Delete(Path.Combine(setup.Game, "icon.png"));

        ExportResult result = GameExporter.Export(setup.Options(new ExportTarget("linux", "x64")));

        Assert.Contains(result.Warnings, w => w.Contains("icon.png", StringComparison.Ordinal) && w.Contains("does not exist", StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Targets))]
    public void AGameWithoutAnIconIsNotGivenTheEnginesMark(string rid)
    {
        Assert.True(ExportTarget.TryParse(rid, out ExportTarget target, out _));
        using var setup = new Setup(target);
        setup.Scratch.Write("game/game.wgam", "<Game name=\"Fixture Game\" organization=\"Test Studio\" version=\"1.2.3\" executable=\"FixtureGame\" identifier=\"org.test.fixturegame\"/>");
        File.Delete(Path.Combine(setup.Game, "icon.png"));

        ExportResult result = GameExporter.Export(setup.Options(target));

        // The operating system's default stays: no icon in the manifest, no image file written beside the game, and nothing of the engine's own icons copied from the runtime folder.
        Assert.Null(GameManifest.Load(result.GameRoot, out _)!.Icon);
        Assert.DoesNotContain(result.Warnings, w => w.Contains("The icon", StringComparison.Ordinal)); // not "silicon"
        Assert.DoesNotContain(result.Files, f => f.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".ico", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".icns", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("libflecs.so")]
    [InlineData("Shaders")]
    [InlineData("shaders")]
    [InlineData("data")]
    [InlineData("game.wgam")]
    [InlineData("icon.png")]
    [InlineData("org.test.fixturegame.desktop")]
    public void AnExecutableNameThatIsAFileOfTheExportIsRefusedBeforeAnythingIsWritten(string name)
    {
        using var setup = new Setup();
        setup.Scratch.Write("game/game.wgam", GameXml.Replace("executable=\"FixtureGame\"", $"executable=\"{name}\"", StringComparison.Ordinal));

        Assert.Contains("is the name of a file or folder of the export", Assert.Throws<ExportException>(() => GameExporter.Export(setup.Options(new ExportTarget("linux", "x64")))).Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(setup.Out));
    }

    [Theory]
    [InlineData("osx-arm64", "data")]     // in a bundle the program is in a folder of its own
    [InlineData("win-x64", "data")]       // data.exe
    public void ANameThatIsTakenElsewhereIsFineWhereItIsNot(string rid, string name)
    {
        Assert.True(ExportTarget.TryParse(rid, out ExportTarget target, out _));
        using var setup = new Setup(target);
        setup.Scratch.Write("game/game.wgam", GameXml.Replace("executable=\"FixtureGame\"", $"executable=\"{name}\"", StringComparison.Ordinal));

        Assert.True(File.Exists(GameExporter.Export(setup.Options(target)).Executable));
    }

    [Fact]
    public void AnErrorOfTheDiskIsAnExportException()
    {
        using var setup = new Setup();
        var target = new ExportTarget("linux", "x64");

        // Below a file: no folder can be made there.
        setup.Scratch.Write("file", "not a folder");
        ExportException below = Assert.Throws<ExportException>(() => GameExporter.Export(setup.Options(target) with { OutputFolder = Path.Combine(setup.Scratch.Path("file"), "out") }));
        Assert.IsAssignableFrom<IOException>(below.InnerException);

        // While the runtime is copied.
        ExportException during = Assert.Throws<ExportException>(() => GameExporter.Export(setup.Options(target), line =>
        {
            if (line.StartsWith("Exporting ", StringComparison.Ordinal))
            {
                File.Delete(Path.Combine(setup.Runtime, "Weft.Runtime"));
                Directory.CreateDirectory(Path.Combine(setup.Out, "libflecs.so"));
            }
        }));
        Assert.NotNull(during.InnerException);
    }

    [Fact]
    public void TheLogSaysWhatIsDone()
    {
        using var setup = new Setup();
        var lines = new List<string>();

        GameExporter.Export(setup.Options(new ExportTarget("linux", "x64"), key: PackKey.Parse(Hex)), lines.Add);

        Assert.Contains(lines, l => l.StartsWith("Exporting Fixture Game 1.2.3 for linux-x64", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("Packed ", StringComparison.Ordinal) && l.Contains("encrypted", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Contains(Hex, StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheExportersOwnLogNeverHoldsTheKeyNotEvenAcrossLines(bool cooked)
    {
        // The editor takes the key out of the lines one by one, and across two lines: this is the other half, that the exporter never says it, read from the real exporter's raw lines.
        using var setup = new Setup();
        var lines = new List<string>();
        PackKey key = PackKey.Parse(Hex);
        string[] forms = [Hex, Hex.ToUpperInvariant(), Convert.ToHexString(key.Bytes), Convert.ToBase64String(key.Bytes)];

        ExportResult result = GameExporter.Export(setup.Options(new ExportTarget("linux", "x64"), cooked, key: key), lines.Add);

        string joined = string.Concat(lines);
        string withBreaks = string.Join('\n', lines);
        foreach (string form in forms)
        {
            Assert.DoesNotContain(form, joined, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(form, withBreaks, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(result.Warnings, w => w.Contains(form, StringComparison.OrdinalIgnoreCase));
        }

        Assert.NotEmpty(lines);
    }

    [Fact]
    public void AnExportThatFailsDoesNotPutTheKeyInItsMessageOrLog()
    {
        using var setup = new Setup();
        var lines = new List<string>();
        setup.Scratch.Write("game/game.wgam", GameXml.Replace("executable=\"FixtureGame\"", "executable=\"libflecs.so\"", StringComparison.Ordinal));   // fails when the runtime is copied
        PackKey key = PackKey.Parse(Hex);

        ExportException e = Assert.Throws<ExportException>(() => GameExporter.Export(setup.Options(new ExportTarget("linux", "x64"), key: key), lines.Add));

        Assert.DoesNotContain(Hex, e.Message + e + string.Concat(lines), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UiPagesAndJavaScriptAreIncludedInExports(bool cooked)
    {
        using var setup = new Setup();
        setup.Scratch.Write("game/ui/page.html", "<!DOCTYPE html><script src=\"app.js\"></script>");
        setup.Scratch.Write("game/ui/style.css", "body {}");
        setup.Scratch.Write("game/ui/app.js", "game.post('hi', true);");

        ExportResult result = GameExporter.Export(setup.Options(new ExportTarget("linux", "x64"), cooked: cooked));

        List<string> packed = Setup.PackedFiles(Path.Combine(result.GameRoot, "data", "game.wpak"), null);
        Assert.Contains("ui/page.html", packed);
        Assert.Contains("ui/style.css", packed);
        Assert.Contains("ui/app.js", packed);
    }
}
