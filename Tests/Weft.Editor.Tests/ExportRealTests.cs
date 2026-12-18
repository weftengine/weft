using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Packs;
using Weft.Editor.Exporting;
using Weft.Export;
using Weft.Native.Ktx;
using Weft.Native.Stb;
using Weft.Native.Tests;
using Xunit;
using KtxApi = Weft.Native.Ktx.Ktx;

namespace Weft.Editor.Tests;

/// <summary>
/// The dialog's model with the real exporter: the shipped-game fixture of the CI exported through <see cref="ExportDialogModel"/> and its worker, over a synthesized runtime folder (an executable header and the key slot
/// stand in for the NativeAOT program, as in the exporter's own tests: a real runtime is a build product), and the check of which assets are imported.
/// </summary>
public sealed class ExportRealTests
{
    private static string FixtureFolder(string name)
    {
        for (string? directory = AppContext.BaseDirectory; directory is not null; directory = Path.GetDirectoryName(directory))
        {
            string candidate = Path.Combine(directory, "Tests", "Fixtures", name);
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new DirectoryNotFoundException($"Tests/Fixtures/{name} was not found above {AppContext.BaseDirectory}.");
    }

    private static void CopyFolder(string from, string to)
    {
        foreach (string file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            string target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
            File.SetAttributes(target, FileAttributes.Normal);
        }
    }

    private static ExportRig FixtureRig()
    {
        var rig = new ExportRig(icon: false);
        Directory.Delete(rig.Game, recursive: true);
        CopyFolder(FixtureFolder("ShippedGame"), rig.Game);
        return rig;
    }

    [Fact]
    public void TheFixtureGameIsExportedFromTheDialogWithoutChangingTheGame()
    {
        using ExportRig rig = FixtureRig();
        string before = ExportRig.Fingerprint(rig.Game);
        var key = new ExportKey(TestKey.Environment(TestKey.Hex));
        using ExportDialogModel model = rig.Model(key);
        model.Cooked = false;

        Assert.True(model.CanStart, model.WhyNot);
        Assert.True(model.Start(out string? problem), problem);
        ExportJobReport report = ExportRig.Finish(model);

        Assert.True(report.Success, report.Error);
        Assert.NotEmpty(report.Log);
        Assert.True(report.Bytes > 0);
        Assert.Contains("Fixture Game", model.Summary);
        string executable = Path.Combine(rig.Out, "FixtureGame");
        Assert.True(File.Exists(executable));
        Assert.True(File.Exists(Path.Combine(rig.Out, "game.wgam")));
        Assert.True(File.Exists(Path.Combine(rig.Out, GameExporter.MarkerFile)));
        string pack = Path.Combine(rig.Out, "data", "game.wpak");

        // The packs are encrypted with the key, and the key is in the executable (masked), and nowhere else as text.
        Assert.ThrowsAny<Exception>(() => PackSource.Open(pack, null).Dispose());
        using (PackSource.Open(pack, PackKey.Parse(TestKey.Hex)))
        {
        }

        byte[] program = File.ReadAllBytes(executable);
        int slot = program.AsSpan().IndexOf(PackKeySlot.Template[..16]);
        Assert.True(slot >= 0);
        Assert.Equal(1, program[slot + 17]);   // the slot is marked used
        byte[] ascii = Encoding.ASCII.GetBytes(TestKey.Hex);
        foreach (string file in Directory.EnumerateFiles(rig.Out, "*", SearchOption.AllDirectories))
        {
            ReadOnlySpan<byte> bytes = File.ReadAllBytes(file);
            Assert.False(bytes.IndexOf(ascii) >= 0, file);
            Assert.False(bytes.IndexOf(Encoding.ASCII.GetBytes(TestKey.Hex.ToUpperInvariant())) >= 0, file);
        }

        foreach (string line in report.Log.Concat(report.Warnings).Append(model.Summary ?? ""))
        {
            Assert.DoesNotContain(TestKey.Hex, line, StringComparison.OrdinalIgnoreCase);
        }

        // The game was only read.
        Assert.Equal(before, ExportRig.Fingerprint(rig.Game));
        Assert.False(rig.Host.ImportGate.IsHeld);
    }

    [Fact]
    public void TheFixtureGameIsExportedCookedAndOnlyTheCacheOfTheGameChanges()
    {
        NativeRequirements.Require(typeof(KtxApi).Assembly, "ktx");
        NativeRequirements.Require(typeof(Stbi).Assembly, "stb_image");
        using ExportRig rig = FixtureRig();
        string before = ExportRig.Fingerprint(rig.Game);
        using ExportDialogModel model = rig.Model(new ExportKey(TestKey.Environment(TestKey.Hex)));
        Assert.True(model.Cooked);

        Assert.True(model.Start(out string? problem), problem);
        ExportJobReport report = ExportRig.Finish(model);

        Assert.True(report.Success, report.Error);
        Assert.Contains(report.Log, line => line.StartsWith("Packed ", StringComparison.Ordinal));
        using (PackSource.Open(Path.Combine(rig.Out, "data", "game.wpak"), PackKey.Parse(TestKey.Hex)))
        {
        }

        // The documented exception: the texture cache in imported/.cooked. Nothing else in the game folder changed (the import ran in a copy).
        Assert.Equal(before, ExportRig.Fingerprint(rig.Game, skip: "imported/"));
    }

    [Fact]
    public void ARunningExportKeepsTheImporterGateAndTheGameSeesNoNewFiles()
    {
        using ExportRig rig = FixtureRig();
        var exporter = new FakeExporter();
        exporter.Proceed.Reset();
        using ExportDialogModel model = rig.Model(null, exporter.Run);
        model.Cooked = false;

        Assert.True(model.Start(out _));
        Assert.True(exporter.Entered.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        Assert.False(rig.Host.ImportGate.TryEnter());   // the reloader's and the asset browser's imports wait
        exporter.Proceed.Set();
        _ = ExportRig.Finish(model);
        Assert.True(SpinWait.SpinUntil(() => rig.Host.ImportGate.TryEnter(), TimeSpan.FromSeconds(30)));
        rig.Host.ImportGate.Exit();
    }

    // ---- Which assets are imported ----

    private static VirtualFileSystem FilesOf(string folder)
    {
        var files = new VirtualFileSystem();
        files.Mount("res://", new DirectorySource(folder, writable: true));
        return files;
    }

    [Fact]
    public void TheScanCountsAssetsThatAreNotImportedOrOutOfDate()
    {
        using var rig = new ExportRig();
        rig.Write("game/models/a.dat", "one");
        rig.Write("game/models/b.dat", "two");
        VirtualFileSystem files = FilesOf(rig.Game);
        rig.Host.Files = files;
        rig.Host.Importers = [new DatImporter()];
        using ExportDialogModel model = rig.Model();

        // Never imported: said once.
        model.StartScan();
        Assert.True(SpinWait.SpinUntil(() => model.Scan is not null, TimeSpan.FromSeconds(30)));
        Assert.Contains("has not been imported", model.Scan!.Skipped);
        Assert.False(rig.Host.ImportGate.IsHeld);

        // Imported, then one file changes and one is added.
        _ = new Weft.Content.Import.AssetImporter(files, rig.Host.Importers).Run();
        rig.Write("game/models/a.dat", "one, changed");
        rig.Write("game/models/c.dat", "three");
        model.Cooked = false;
        model.Cooked = true;
        Assert.True(SpinWait.SpinUntil(() => model.Scan is { Skipped: null }, TimeSpan.FromSeconds(30)));

        ImportScanResult scan = model.Scan!;
        Assert.Equal(3, scan.Checked);
        Assert.Equal(1, scan.NotImported);
        Assert.Equal(1, scan.Stale);
        Assert.Equal(["res://models/a.dat", "res://models/c.dat"], scan.Examples.Order(StringComparer.Ordinal));
        ExportCheck check = model.Checks.Single(c => c.Text.Contains("out of date", StringComparison.Ordinal));
        Assert.Equal(ExportCheckLevel.Warning, check.Level);
        Assert.True(model.CanStart, model.WhyNot);   // advice only: a cooked export imports in a copy
        Assert.False(rig.Host.ImportGate.IsHeld);

        // An export that is not cooked has nothing to say about it.
        model.Cooked = false;
        Assert.DoesNotContain(model.Checks, c => c.Text.Contains("out of date", StringComparison.Ordinal));
    }

    [Fact]
    public void AMaterialWhoseCustomShaderIsNotImportedIsAnErrorOfAnExportThatPacksTheFilesAsTheyAre()
    {
        NativeRequirements.Require(typeof(Weft.Native.Slang.Slang).Assembly, "slang_c");
        using var rig = new ExportRig();
        rig.Write("game/shaders/green.slang", "MaterialGraphOutput evaluateMaterialGraph(Material material) { }");
        rig.Write("game/materials/green.wmat", "<Material version=\"1\" shader=\"res://shaders/green.slang\"/>");
        rig.Host.Files = FilesOf(rig.Game);
        rig.Host.Importers = [new Weft.Rendering.Shaders.ShaderImporter()];
        using ExportDialogModel model = rig.Model();
        model.Cooked = false;
        Assert.True(SpinWait.SpinUntil(() => model.Scan is not null, TimeSpan.FromSeconds(30)));

        ExportCheck check = model.Checks.Single(c => c.Text.Contains("shaders/green.slang", StringComparison.Ordinal));

        Assert.Equal(ExportCheckLevel.Error, check.Level);
        Assert.Contains("materials/green.wmat", check.Text, StringComparison.Ordinal);
        Assert.Contains("no compiled artifact", check.Text, StringComparison.Ordinal);
        Assert.False(model.CanStart);

        // A cooked export imports the game in a copy, where the compiler is (here): nothing to report.
        model.Cooked = true;
        Assert.True(SpinWait.SpinUntil(() => !model.IsScanning, TimeSpan.FromSeconds(30)));
        Assert.DoesNotContain(model.Checks, c => c.Level == ExportCheckLevel.Error && c.Text.Contains("shaders/green.slang", StringComparison.Ordinal));
    }

    [Fact]
    public void TheScanStepsAsideForAnImportThatRuns()
    {
        using var rig = new ExportRig();
        rig.Host.Files = FilesOf(rig.Game);
        using ExportDialogModel model = rig.Model();
        Assert.True(rig.Host.ImportGate.TryEnter());

        model.StartScan();

        Assert.True(SpinWait.SpinUntil(() => model.Scan is not null, TimeSpan.FromSeconds(30)));
        Assert.Equal("an import is running", model.Scan!.Skipped);
        Assert.True(rig.Host.ImportGate.IsHeld);   // still the importer's
        rig.Host.ImportGate.Exit();
    }
}
