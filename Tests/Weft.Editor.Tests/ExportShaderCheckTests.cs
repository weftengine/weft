using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Editor.Exporting;
using Weft.Export;
using Weft.Native.Tests;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>
/// The Export window and the materials' custom shaders: the exporter makes the check itself (so that clicking Export before the early look has finished cannot ship a stale artifact), and the early look for an
/// export that is not cooked only looks at the materials' shaders, and can be stopped.
/// </summary>
public sealed class ExportShaderCheckTests
{
    /// <summary>Takes <c>.dat</c> files and counts how often it is asked: every look at an asset's status asks.</summary>
    private sealed class CountingImporter : IAssetImporter
    {
        private int _asked;

        public int Asked => Volatile.Read(ref _asked);

        public string Name => "counting";

        public IReadOnlyList<string> Extensions { get; } = [".dat"];

        public string Fingerprint => "1";

        public bool Takes(string source, byte[] bytes)
        {
            _ = Interlocked.Increment(ref _asked);
            return true;
        }

        public ImportResult? Import(ImportContext context) => new(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(context.Bytes).ToUpperInvariant()), ".up");
    }

    /// <summary>Takes <c>.slang</c> files like the shader importer does for a material shader, with no compiler needed.</summary>
    private sealed class FakeShaderImporter : IAssetImporter
    {
        public string Name => "shader";

        public IReadOnlyList<string> Extensions { get; } = [".slang"];

        public string Fingerprint => "1";

        public ImportResult? Import(ImportContext context) => new([1, 2, 3], ".wshd");
    }

    private static VirtualFileSystem FilesOf(string folder)
    {
        var files = new VirtualFileSystem();
        files.Mount("res://", new DirectorySource(folder, writable: true));
        return files;
    }

    private static void WriteShadedMaterial(ExportRig rig)
    {
        rig.Write("game/shaders/green.slang", "MaterialGraphOutput evaluateMaterialGraph(Material material) { }");
        rig.Write("game/materials/green.wmat", "<Material version=\"1\" shader=\"res://shaders/green.slang\"/>");
    }

    [Fact]
    public void AnExportStartedBeforeAnyEarlyLookIsRefusedByTheExporterAndWritesNothing()
    {
        using var rig = new ExportRig();
        WriteShadedMaterial(rig);
        rig.Host.Importers = [new FakeShaderImporter()];
        using ExportDialogModel model = rig.Model();      // no files in the host: the early look never runs
        model.Cooked = false;
        Assert.Null(model.Scan);
        Assert.False(model.IsScanning);

        Assert.True(model.Start(out string? problem), problem);   // the dialog has nothing to say yet
        ExportJobReport report = ExportRig.Finish(model);

        Assert.False(report.Success);
        Assert.Contains("materials/green.wmat", report.Error, StringComparison.Ordinal);
        Assert.Contains("no compiled artifact", report.Error, StringComparison.Ordinal);
        Assert.False(Directory.Exists(rig.Out));
        Assert.False(rig.Host.ImportGate.IsHeld);
    }

    [Fact]
    public void ANonCookedExportsEarlyLookOnlyReadsTheMaterialsShadersNotEveryAssetOfTheProject()
    {
        using var rig = new ExportRig();
        var counting = new CountingImporter();
        for (int i = 0; i < 20; i++)
        {
            rig.Write($"game/models/m{i}.dat", "data " + i);
        }

        VirtualFileSystem files = FilesOf(rig.Game);
        rig.Host.Files = files;
        rig.Host.Importers = [counting, new FakeShaderImporter()];
        Assert.True(new AssetImporter(files, rig.Host.Importers).Run().Success);
        int before = counting.Asked;
        using ExportDialogModel model = rig.Model();

        model.Cooked = false;
        Assert.True(SpinWait.SpinUntil(() => model.Scan is not null, TimeSpan.FromSeconds(30)));

        Assert.Equal(before, counting.Asked);                 // no asset was hashed for an answer that is not shown
        Assert.Null(model.Scan!.Skipped);
        Assert.False(rig.Host.ImportGate.IsHeld);

        // Cooked, it reports them: the other kind of look follows (even when the first one is still running).
        model.Cooked = true;
        Assert.True(SpinWait.SpinUntil(() => model.Scan is { Checked: > 0 }, TimeSpan.FromSeconds(30)));
        Assert.True(counting.Asked > before);
        Assert.Equal(20, model.Scan!.Checked);
    }

    [Fact]
    public async System.Threading.Tasks.Task TheLookAtTheMaterialsCanBeCancelledBetweenTwoOfThem()
    {
        using var rig = new ExportRig();
        for (int i = 0; i < 5; i++)
        {
            rig.Write($"game/materials/m{i}.wmat", "<Material version=\"1\" shader=\"res://shaders/green.slang\"/>");
        }

        rig.Write("game/shaders/green.slang", "MaterialGraphOutput evaluateMaterialGraph(Material material) { }");
        VirtualFileSystem files = FilesOf(rig.Game);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();

        Assert.Throws<OperationCanceledException>(() => MaterialShaderExportCheck.Uses(files, [new FakeShaderImporter()], cancel.Token));

        ImportScanResult result = await ImportScan.Start(files, [new FakeShaderImporter()], rig.Host.ImportGate, all: false, cancel.Token);
        Assert.Equal("the check was cancelled", result.Skipped);
        Assert.False(rig.Host.ImportGate.IsHeld);
    }
}
