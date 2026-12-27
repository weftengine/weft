using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Export;

namespace Weft.Editor.Exporting;

/// <summary>What <see cref="ImportScan"/> found.</summary>
/// <param name="Checked">How many assets an importer takes.</param>
/// <param name="NotImported">How many of them have no artifact yet.</param>
/// <param name="Stale">How many have an artifact older than the file (or its settings).</param>
/// <param name="Examples">The first few that are not up to date, as virtual paths.</param>
/// <param name="Skipped">The scan did not run, and why (an import was running); null when it ran.</param>
public sealed record ImportScanResult(int Checked, int NotImported, int Stale, IReadOnlyList<string> Examples, string? Skipped)
{
    /// <summary>The materials whose custom shader is not imported or is out of date (<see cref="MaterialShaderExportCheck.Uses"/>); <see cref="MaterialShaderExportCheck.Problems(IReadOnlyList{MaterialShaderUse}, bool, bool?)"/> says which of them matter for an export.</summary>
    public IReadOnlyList<MaterialShaderUse> ShaderUses { get; init; } = [];

    /// <summary>Some asset is not imported or is out of date.</summary>
    public bool HasWork => NotImported + Stale > 0;
}

/// <summary>
/// Looks, on a worker thread, at which assets of the game are not imported or are out of date (<see cref="AssetImporter.StatusOf"/>), without changing anything: the export of a cooked game imports in a copy, so it is right
/// either way, and this only says that the export has more to do than it would. It holds the importer gate while it looks (the hot reloader writes the import index, which the scan reads), and gives it back when it ends.
/// An export that is not cooked has no use for the status of every asset (it packs the files as they are), so for it only the materials' shaders are looked at (<see cref="MaterialShaderExportCheck"/>): hashing
/// every asset of a big project to throw the result away is what <c>all</c> being false avoids.
/// </summary>
public static class ImportScan
{
    /// <summary>How many example paths a result keeps.</summary>
    public const int MaxExamples = 5;

    /// <summary>Starts the scan. When the gate is taken the result says so and nothing was looked at.</summary>
    /// <param name="files">The project's files.</param>
    /// <param name="importers">The importers of the game.</param>
    /// <param name="gate">The importer gate: taken for the scan, given back at its end.</param>
    /// <param name="all">Look at every asset of the project (a cooked export reports them); false looks only at the materials' shaders.</param>
    /// <param name="cancellation">Stops the scan between two assets (and between two materials, for the shaders).</param>
    public static Task<ImportScanResult> Start(VirtualFileSystem files, IReadOnlyList<IAssetImporter> importers, Assets.ImportGate gate, bool all, CancellationToken cancellation)
    {
        if (!gate.TryEnter())
        {
            return Task.FromResult(new ImportScanResult(0, 0, 0, [], "an import is running"));
        }

        return Task.Factory.StartNew(
            () =>
            {
                try
                {
                    return Run(files, importers, all, cancellation);
                }
                finally
                {
                    gate.Exit();
                }
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    private static ImportScanResult Run(VirtualFileSystem files, IReadOnlyList<IAssetImporter> importers, bool all, CancellationToken cancellation)
    {
        IReadOnlyList<MaterialShaderUse> uses;
        try
        {
            uses = MaterialShaderExportCheck.Uses(files, importers, cancellation);
        }
        catch (OperationCanceledException)
        {
            return new ImportScanResult(0, 0, 0, [], "the check was cancelled");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            uses = [];
        }

        return (all ? Scan(files, importers, cancellation) : new ImportScanResult(0, 0, 0, [], null)) with { ShaderUses = uses };
    }

    private static ImportScanResult Scan(VirtualFileSystem files, IReadOnlyList<IAssetImporter> importers, CancellationToken cancellation)
    {
        // A project that was never imported loads its files from their sources: say it once, not once per file.
        if (!files.FileExists("res://" + AssetImporter.CacheFolder + "/index.xml"))
        {
            return new ImportScanResult(0, 0, 0, [], "the project has not been imported");
        }

        string[] extensions = [.. importers.SelectMany(i => i.Extensions)];
        var importer = new AssetImporter(files, importers);
        int total = 0;
        int missing = 0;
        int stale = 0;
        var examples = new List<string>();
        try
        {
            IReadOnlyDictionary<string, ImportEntry> index = AssetImporter.LoadIndexBySource(files);
            foreach (string path in files.EnumerateFiles("res://", "*", recursive: true))
            {
                cancellation.ThrowIfCancellationRequested();
                string relative = path["res://".Length..];
                if (relative.StartsWith(AssetImporter.CacheFolder + "/", StringComparison.Ordinal) || relative.Split('/').Any(s => s.StartsWith('.'))
                    || !extensions.Any(e => relative.EndsWith(e, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                AssetStatus status = importer.StatusOf(relative, index);
                if (status == AssetStatus.NotImportable)
                {
                    continue;
                }

                total++;
                if (status != AssetStatus.UpToDate)
                {
                    if (status == AssetStatus.NotImported)
                    {
                        missing++;
                    }
                    else
                    {
                        stale++;
                    }

                    if (examples.Count < MaxExamples)
                    {
                        examples.Add(path);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            return new ImportScanResult(total, missing, stale, examples, "the check was cancelled");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new ImportScanResult(total, missing, stale, examples, $"a file could not be read ({e.Message})");
        }

        return new ImportScanResult(total, missing, stale, examples, null);
    }
}
