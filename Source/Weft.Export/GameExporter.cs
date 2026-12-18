using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Weft.Content;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Content.Packages;
using Weft.Content.Packs;

namespace Weft.Export;

/// <summary>
/// Exports a game: a folder that runs on its own. It holds the runtime of the target platform renamed to the game's executable name, the runtime's native libraries and compiled shaders, the game's
/// files in <c>data/game.wpak</c> (encrypted when there is a key, which is then also written into the executable, see <see cref="PackKeySlot"/>), and the game's <c>game.wgam</c>. See <see cref="ExportLayout"/>
/// for where each goes. The game folder is only read: it is copied before it is imported.
/// </summary>
public static class GameExporter
{
    /// <summary>The file in an output folder that holds the <see cref="ExportRecord"/> of the export that made it: what a later export may delete there, and nothing else.</summary>
    public const string MarkerFile = ".weft-export";

    /// <summary>The folder-relative names a game's pack never holds: the packs themselves, dev mods, the manifest (it is written beside the pack), and the Steam switch of a development folder. What the export looks at (<see cref="MaterialShaderExportCheck"/>) leaves them out too.</summary>
    public static IReadOnlyList<string> NeverPacked { get; } = ["data/", "dev_mods/", GameManifest.FileName, "steam_appid.txt"];

    /// <summary>Exports the game.</summary>
    /// <param name="options">What to export and where.</param>
    /// <param name="log">Told what is being done, one line at a time; may be null.</param>
    /// <exception cref="ExportException">The game cannot be exported; the message says why.</exception>
    /// <exception cref="OperationCanceledException"><see cref="ExportOptions.Cancellation"/> was cancelled.</exception>
    public static ExportResult Export(ExportOptions options, Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        log ??= static _ => { };
        string gameFolder = Path.GetFullPath(options.GameFolder);
        if (!Directory.Exists(gameFolder))
        {
            throw new ExportException($"{gameFolder} is not a folder.");
        }

        GameManifest manifest = LoadManifest(gameFolder);
        if (!ExportTarget.Supported.Contains(options.Target))
        {
            throw new ExportException($"'{options.Target.Rid}' is not a target the engine can export for. The targets are {ExportTarget.SupportedList}.");
        }

        string runtime = RuntimeFolder.Resolve(options.RuntimeDirectory, options.Target);
        ExportLayout layout = ExportLayout.For(options.Target, manifest, options.OutputFolder);

        // Before anything is written, and here so that no way of exporting can skip it: a material whose custom shader has no compiled artifact, and cannot get one where this runs, would be drawn with the standard shading.
        IReadOnlyList<string> shaderProblems = MaterialShaderExportCheck.Problems(gameFolder, options.Importers, options.Cooked, cancellation: options.Cancellation);
        if (shaderProblems.Count > 0)
        {
            throw new ExportException(string.Join(Environment.NewLine, shaderProblems));
        }

        ExportJournal journal = PrepareOutput(gameFolder, layout.Output, options.Target);
        try
        {
            ExportResult result = Make(options, gameFolder, manifest, runtime, layout, journal, log);
            journal.Finish();
            return result;
        }
        catch
        {
            journal.SaveAfterFailure();   // unfinished, with what is there: the next export replaces exactly that
            throw;
        }
    }

    private static ExportResult Make(ExportOptions options, string gameFolder, GameManifest manifest, string runtime, ExportLayout layout, ExportJournal journal, Action<string> log)
    {
        CancellationToken cancellation = options.Cancellation;
        var warnings = new List<string>();

        log($"Exporting {manifest.Name} {manifest.Version} for {options.Target.Rid} into {layout.Output}");
        cancellation.ThrowIfCancellationRequested();
        CopyRuntime(runtime, layout, journal, log, cancellation);
        journal.Save();

        string[] exclude = [.. NeverPacked, .. IconExclusion(manifest)];
        cancellation.ThrowIfCancellationRequested();
        journal.Plan([layout.PackPath]);
        PackGame(options, gameFolder, layout, exclude, log, cancellation);
        journal.Save();
        cancellation.ThrowIfCancellationRequested();
        if (options.Key is null)
        {
            warnings.Add($"{PackKey.EnvironmentVariable} is not set: the packs are not encrypted.");
        }
        else
        {
            int copies = PackKeySlot.Write(layout.ExecutablePath, options.Key);
            log(copies == 1 ? "Wrote the pack key into the executable" : $"Wrote the pack key into the executable ({copies} places)");
        }

        cancellation.ThrowIfCancellationRequested();
        byte[]? icon = ReadIcon(gameFolder, manifest, warnings);
        var context = new PlatformPackagingContext { Options = options, Manifest = manifest, Layout = layout, IconFile = icon, Warnings = warnings, Log = log };
        PlatformPackaging.For(options.Target).Apply(context);

        File.WriteAllText(Path.Combine(layout.GameRoot, GameManifest.FileName), manifest.WithIcon(context.ExportedIcon).ToXml(), new UTF8Encoding(false));

        List<string> files = [.. Directory.EnumerateFiles(layout.Output, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(layout.Output, f).Replace('\\', '/'))
            .Where(f => f != MarkerFile)
            .Order(StringComparer.Ordinal)];
        return new ExportResult(layout.ExecutablePath, layout.GameRoot, files, warnings);
    }

    private static GameManifest LoadManifest(string gameFolder)
    {
        GameManifest? manifest = GameManifest.Load(gameFolder, out IReadOnlyList<string> problems);
        if (problems.Count > 0)
        {
            throw new ExportException($"{GameManifest.FileName} of {gameFolder} is wrong:{Environment.NewLine}{string.Join(Environment.NewLine, problems)}");
        }

        if (manifest is null)
        {
            throw new ExportException($"{gameFolder} has no {GameManifest.FileName}: a game needs one (name, organization, version) to be exported.");
        }

        // The runtime that is exported is this engine's: a game that names other engines is not exported with it.
        if (manifest.CheckEngine() is { } engineProblem)
        {
            throw new ExportException($"{GameManifest.FileName} of {gameFolder}: {engineProblem}");
        }

        return manifest;
    }

    /// <summary>
    /// Checks that the output folder may be written, deletes what an earlier export's record lists (see <see cref="ExportFolder.Clear"/>: nothing else is ever deleted), and writes the record of this export, unfinished. The
    /// checks of where the folder is are made on the real paths (links resolved) as well as the typed ones, and the clearing examines its folder again itself, so that nothing checked earlier is trusted.
    /// </summary>
    private static ExportJournal PrepareOutput(string gameFolder, string output, ExportTarget target)
    {
        StringComparison comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        foreach ((string gamePath, string outputPath) in new[] { (gameFolder, output), (ExportFolder.RealPath(gameFolder), ExportFolder.RealPath(output)) })
        {
            string game = Path.TrimEndingDirectorySeparator(gamePath) + Path.DirectorySeparatorChar;
            string where = Path.TrimEndingDirectorySeparator(outputPath) + Path.DirectorySeparatorChar;
            if (where.StartsWith(game, comparison))
            {
                throw new ExportException($"The output folder {output} is inside the game folder {gameFolder}: export somewhere else, or the export would be packed into the game.");
            }

            if (game.StartsWith(where, comparison))
            {
                throw new ExportException($"The game folder {gameFolder} is inside the output folder {output}: it would be deleted. Export somewhere else.");
            }
        }

        if (File.Exists(output))
        {
            throw new ExportException($"{output} is a file.");
        }

        _ = ExportFolder.Clear(output);

        // The record is written from the start: an export that fails halfway can be done again over its leftovers.
        Directory.CreateDirectory(output);
        var journal = new ExportJournal(output, target.Rid);
        journal.Begin();
        return journal;
    }

    /// <summary>Copies what <see cref="RuntimeFolder.Ships"/> says into the executable's folder, the program under the game's executable name.</summary>
    private static void CopyRuntime(string runtime, ExportLayout layout, ExportJournal journal, Action<string> log, CancellationToken cancellation)
    {
        bool windows = layout.Target.Os == "win";
        string program = RuntimeFolder.ProgramPath(runtime, windows);
        Directory.CreateDirectory(layout.ExecutableDirectory);
        var copies = new List<(string Source, string Destination, string Relative)>();
        foreach (string file in Directory.EnumerateFiles(runtime, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            string relative = Path.GetRelativePath(runtime, file).Replace('\\', '/');
            if (RuntimeFolder.Ships(relative))
            {
                copies.Add((file, string.Equals(file, program, StringComparison.Ordinal) ? layout.ExecutablePath : Path.Combine(layout.ExecutableDirectory, relative), relative));
            }
        }

        // The record lists what is about to be copied before any of it is: an export that is killed halfway leaves a record that is the copy's.
        journal.Plan(copies.Select(c => c.Destination));
        foreach ((string file, string destination, string relative) in copies)
        {
            cancellation.ThrowIfCancellationRequested();
            if (File.Exists(destination))
            {
                throw new ExportException($"The executable name '{Path.GetFileName(layout.ExecutablePath)}' is the name of a file of the runtime ({relative}): give the game another executable in {GameManifest.FileName}.");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination);
        }

        log($"Copied {copies.Count} runtime files");
    }

    /// <summary>Packs the game into <c>data/game.wpak</c>: the folder itself, or when cooked a copy of it that has been imported.</summary>
    private static void PackGame(ExportOptions options, string gameFolder, ExportLayout layout, string[] exclude, Action<string> log, CancellationToken cancellation)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(layout.PackPath)!);
        string? staging = null;
        try
        {
            string folder = gameFolder;
            if (options.Cooked)
            {
                staging = Directory.CreateTempSubdirectory("weft-export-").FullName;
                CopyGame(gameFolder, staging, exclude, cancellation);
                cancellation.ThrowIfCancellationRequested();
                Import(staging, options.Importers, log);
                folder = staging;
            }

            cancellation.ThrowIfCancellationRequested();
            PackReport report = GamePacker.Pack(new PackRequest
            {
                Folder = folder,
                Output = layout.PackPath,
                Cooked = options.Cooked,
                AllowNothingImported = true,
                TextureProfile = options.Target.TextureProfile,
                TextureCache = Path.Combine(gameFolder, AssetImporter.CacheFolder, ".cooked"), // the game's own folder: the copy that is packed is deleted, the cache is not
                Key = options.Key,
                Exclude = exclude,
            });
            log($"Packed {report.Added} files ({report.RawBytes / 1024.0 / 1024.0:F1} MiB) into {report.Parts.Count} part(s), {report.PackedBytes / 1024.0 / 1024.0:F1} MiB{(options.Key is null ? "" : ", encrypted")}"
                + (report.CookedDocuments > 0 ? $", {report.CookedDocuments} cooked" : ""));
            if (report.TexturesTranscoded + report.TexturesCached > 0)
            {
                log($"Cooked {report.TexturesTranscoded + report.TexturesCached} textures for {options.Target.Rid}: {report.TexturesTranscoded} transcoded, {report.TexturesCached} from the cache");
            }
        }
        catch (Exception e) when (e is ContentException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new ExportException(e.Message, e);
        }
        finally
        {
            if (staging is not null)
            {
                try
                {
                    Directory.Delete(staging, recursive: true);
                }
                catch (IOException)
                {
                    // A temporary folder that could not be deleted is not worth failing an export for.
                }
            }
        }
    }

    /// <summary>Copies the game, less what <paramref name="exclude"/> and the dot-names leave out. The <c>imported/</c> folder comes along, so that artifacts that are up to date are not made again.</summary>
    private static void CopyGame(string gameFolder, string staging, string[] exclude, CancellationToken cancellation)
    {
        foreach (string file in Directory.EnumerateFiles(gameFolder, "*", SearchOption.AllDirectories))
        {
            cancellation.ThrowIfCancellationRequested();
            string relative = Path.GetRelativePath(gameFolder, file).Replace('\\', '/');
            if (relative.Split('/').Any(segment => segment.StartsWith('.')) || exclude.Any(x => relative.StartsWith(x, StringComparison.Ordinal)))
            {
                continue;
            }

            string destination = Path.Combine(staging, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination);
        }
    }

    private static void Import(string folder, IReadOnlyList<IAssetImporter>? importers, Action<string> log)
    {
        var files = new VirtualFileSystem();
        files.Mount("res://", new DirectorySource(folder, writable: true));
        ImportReport report = new AssetImporter(files, importers).Run();
        log($"Imported {report.Imported.Count}, up to date {report.UpToDate.Count}, removed {report.Removed.Count}");
        if (!report.Success)
        {
            throw new ExportException("Importing the game failed:" + Environment.NewLine + string.Join(Environment.NewLine, report.Failed.Select(f => $"{f.Source}: {f.Message}")));
        }
    }

    /// <summary>The icon file is not part of the game's pack: it is in the executable or the bundle, or written beside the pack by the platform's step.</summary>
    private static IEnumerable<string> IconExclusion(GameManifest manifest) => manifest.Icon is { } icon ? [icon.Replace('\\', '/').TrimStart('/')] : [];

    private static byte[]? ReadIcon(string gameFolder, GameManifest manifest, List<string> warnings)
    {
        if (manifest.Icon is not { } icon)
        {
            return null;
        }

        string file = Path.Combine(gameFolder, icon);
        if (!File.Exists(file))
        {
            warnings.Add($"The icon {icon} named in {GameManifest.FileName} does not exist: the game has no icon.");
            return null;
        }

        return File.ReadAllBytes(file);
    }
}
