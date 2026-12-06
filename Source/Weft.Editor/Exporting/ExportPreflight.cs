using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Weft.Content.Assets;
using Weft.Content.Packages;
using Weft.Editor.Editing;
using Weft.Export;

namespace Weft.Editor.Exporting;

/// <summary>What the output folder is, as far as an export is concerned.</summary>
public enum OutputState
{
    /// <summary>None was given, or it cannot be used: see the checks.</summary>
    Unusable,

    /// <summary>It does not exist or is empty: the export makes it.</summary>
    Free,

    /// <summary>It holds an earlier export, as its record says (<see cref="ExportRecord"/>: it parses and lists everything in the folder): the export deletes what the record lists, after the person said so.</summary>
    EarlierExport,
}

/// <summary>
/// The pre-flight checks of an export, each as a pure function of the disk: the manifest, the entry scene, the icon, the engine range, the output folder and the runtime. They say what <see cref="GameExporter"/> would
/// say, before it is started, and the exporter keeps its own checks: a check here is advice that arrives early, not the only guard.
/// </summary>
public static class ExportPreflight
{
    /// <summary>The largest icon file the checks decode (the exporter's limit is on the picture's pixels; this keeps a check from reading a file of gigabytes).</summary>
    public const long MaxIconBytes = 32L * 1024 * 1024;

    private static StringComparison Comparison => OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    /// <summary>
    /// The folders an export may never go into: the folder of the running editor, and the <c>Bin</c> folder of the engine's checkout it runs from (the build output, which an export would fill with a game).
    /// </summary>
    public static IReadOnlyList<string> EngineFolders()
    {
        var folders = new List<string>();
        string own = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory));
        folders.Add(own);
        for (DirectoryInfo? directory = new(own); directory is not null; directory = directory.Parent)
        {
            if (directory.Name == "Bin")
            {
                folders.Add(directory.FullName);
                break;
            }
        }

        return folders;
    }

    /// <summary>
    /// The checks of the manifest and what it names, read from the disk as the exporter reads it (<see cref="GameManifest.Load"/>, the same parser the Project settings window delegates to): the file is there and valid, the engine
    /// range holds the running engine, the entry scene exists, the icon is there, decodes and is big enough.
    /// </summary>
    /// <param name="gameFolder">The game folder.</param>
    /// <param name="iconCache">What the last look at the icon found, kept so that an unchanged icon is not decoded again; updated.</param>
    /// <param name="manifest">The manifest, when it was read.</param>
    public static List<ExportCheck> CheckManifest(string gameFolder, ref IconLook? iconCache, out GameManifest? manifest)
    {
        var checks = new List<ExportCheck>();
        manifest = GameManifest.Load(gameFolder, out IReadOnlyList<string> problems);
        if (problems.Count > 0)
        {
            foreach (string problem in problems)
            {
                checks.Add(new ExportCheck(ExportCheckLevel.Error, $"{GameManifest.FileName} is wrong: {problem}"));
            }

            checks.Add(new ExportCheck(ExportCheckLevel.Error, $"Fix {GameManifest.FileName} in Project > Settings, or in a text editor."));
            manifest = null;
            return checks;
        }

        if (manifest is null)
        {
            checks.Add(new ExportCheck(ExportCheckLevel.Error, $"The game has no {GameManifest.FileName}: it needs one (name, organization, version) to be exported. Project > Settings makes it."));
            return checks;
        }

        if (manifest.CheckEngine() is { } engine)
        {
            checks.Add(new ExportCheck(ExportCheckLevel.Error, engine));
        }

        if (manifest.EntryScene is { } scene && !File.Exists(Path.Combine(gameFolder, scene.Replace('/', Path.DirectorySeparatorChar))))
        {
            checks.Add(new ExportCheck(ExportCheckLevel.Error, $"The entry scene {scene} does not exist: the game would start with nothing to show. Choose one in Project > Settings."));
        }

        if (manifest.Icon is { } icon)
        {
            checks.AddRange(CheckIcon(gameFolder, icon, ref iconCache));
        }
        else
        {
            checks.Add(new ExportCheck(ExportCheckLevel.Info, "The game has no icon: the exported program has the platform's default one."));
        }

        return checks;
    }

    /// <summary>What a look at the icon file found; kept to look again only when the file changed.</summary>
    /// <param name="Path">The file.</param>
    /// <param name="Length">Its size.</param>
    /// <param name="Stamp">Its last write time.</param>
    /// <param name="Checks">What was found.</param>
    public sealed record IconLook(string Path, long Length, long Stamp, IReadOnlyList<ExportCheck> Checks);

    private static IReadOnlyList<ExportCheck> CheckIcon(string gameFolder, string icon, ref IconLook? cache)
    {
        string physical = Path.Combine(gameFolder, icon.Replace('/', Path.DirectorySeparatorChar));
        FileInfo info;
        try
        {
            info = new FileInfo(physical);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return [new ExportCheck(ExportCheckLevel.Error, $"The icon {icon} cannot be read: {e.Message}")];
        }

        if (!info.Exists)
        {
            return [new ExportCheck(ExportCheckLevel.Warning, $"The icon {icon} named in {GameManifest.FileName} does not exist: the game has no icon.")];
        }

        if (info.Length > MaxIconBytes)
        {
            return [new ExportCheck(ExportCheckLevel.Error, $"The icon {icon} is {info.Length / (1024 * 1024)} MB: an icon that big is not read (the limit is {MaxIconBytes / (1024 * 1024)} MB).")];
        }

        long stamp = info.LastWriteTimeUtc.Ticks;
        if (cache is { } known && known.Path == physical && known.Length == info.Length && known.Stamp == stamp)
        {
            return known.Checks;
        }

        List<ExportCheck> found = [];
        try
        {
            IconImages decoded = IconImages.Load(File.ReadAllBytes(physical));
            found.AddRange(decoded.Warnings.Select(w => new ExportCheck(ExportCheckLevel.Warning, w)));
        }
        catch (Exception e) when (e is ExportException or IOException or UnauthorizedAccessException)
        {
            found.Add(new ExportCheck(ExportCheckLevel.Error, $"The icon {icon} cannot be used: {e.Message}"));
        }

        cache = new IconLook(physical, info.Length, stamp, found);
        return found;
    }

    /// <summary>
    /// The checks of the output folder: given, a full path, not the game (or inside it, or holding it), not inside the folders in <paramref name="protectedFolders"/>, not a file, and when it has files, an earlier export (the
    /// exporter's rule, <see cref="ExportFolder.Inspect"/>: its record parses and lists everything in the folder, so that nothing of the person's is deleted).
    /// </summary>
    /// <param name="gameFolder">The game folder.</param>
    /// <param name="output">What the person typed or chose.</param>
    /// <param name="protectedFolders">The folders nothing is exported into (see <see cref="EngineFolders"/>).</param>
    /// <param name="state">What the folder is.</param>
    public static List<ExportCheck> CheckOutput(string gameFolder, string output, IReadOnlyList<string> protectedFolders, out OutputState state)
    {
        state = OutputState.Unusable;
        if (string.IsNullOrWhiteSpace(output))
        {
            return [new ExportCheck(ExportCheckLevel.Error, "Choose the folder to export into.")];
        }

        if (!Path.IsPathRooted(output.Trim()))
        {
            return [new ExportCheck(ExportCheckLevel.Error, "Give the full path of the folder to export into.")];
        }

        string full;
        string real;
        string game;
        try
        {
            full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(output.Trim()));
            real = Path.TrimEndingDirectorySeparator(VirtualPaths.RealPath(full));
            game = Path.TrimEndingDirectorySeparator(VirtualPaths.RealPath(Path.GetFullPath(gameFolder)));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return [new ExportCheck(ExportCheckLevel.Error, $"'{output}' is not a usable folder name: {e.Message}")];
        }

        if (IsInside(real, game))
        {
            return [new ExportCheck(ExportCheckLevel.Error, $"{full} is the game folder or inside it: export somewhere else, or the export would be packed into the game.")];
        }

        if (IsInside(game, real))
        {
            return [new ExportCheck(ExportCheckLevel.Error, $"The game folder {game} is inside {full}: the export would delete it. Export somewhere else.")];
        }

        foreach (string engine in protectedFolders)
        {
            string protectedReal = Path.TrimEndingDirectorySeparator(VirtualPaths.RealPath(Path.GetFullPath(engine)));
            if (IsInside(real, protectedReal))
            {
                return [new ExportCheck(ExportCheckLevel.Error, $"{full} is the engine's own folder ({engine}) or inside it: that is where the editor and the build output are. Export somewhere else.")];
            }
        }

        if (File.Exists(full))
        {
            return [new ExportCheck(ExportCheckLevel.Error, $"{full} is a file, not a folder.")];
        }

        // The folder is looked at by the exporter's own rules (see ExportFolder): an earlier export only when its record parses and lists everything in the folder; the files it lists are what is deleted, nothing else.
        ExportFolderState found = ExportFolder.Inspect(full);
        switch (found.Kind)
        {
            case ExportFolderKind.Earlier:
                state = OutputState.EarlierExport;
                return [new ExportCheck(ExportCheckLevel.Warning, $"{full} holds an earlier export made by this editor or the engine's exporter ({found.Record!.Entries.Count} files and folders in its record): they are deleted first, nothing else. Confirm to replace it.")];
            case ExportFolderKind.Refused:
                return [new ExportCheck(ExportCheckLevel.Error, found.Problem!)];
            default:
                state = OutputState.Free;
                return [];
        }
    }

    /// <summary>
    /// The runtime folder an export of <paramref name="target"/> would use and what is wrong with it: the folder given, else the one found (<see cref="RuntimeFolder.Find"/>). It has to be a published NativeAOT runtime
    /// for the target; the CoreCLR development build (a program with a <c>Weft.Runtime.dll</c> beside it) is refused, because a game exported from it would need the .NET runtime installed.
    /// </summary>
    /// <param name="given">The folder the person chose, or null to look.</param>
    /// <param name="target">The platform.</param>
    /// <param name="folder">The folder to export from, when it is usable.</param>
    /// <param name="find">Looks for a runtime when none is given; null for <see cref="RuntimeFolder.Find"/>. A test says where there is none.</param>
    public static List<ExportCheck> CheckRuntime(string? given, ExportTarget target, out string? folder, Func<string?>? find = null)
    {
        folder = null;
        string? candidate = string.IsNullOrWhiteSpace(given) ? (find ?? RuntimeFolder.Find)() : Path.GetFullPath(given.Trim());
        if (candidate is null)
        {
            return [new ExportCheck(
                ExportCheckLevel.Error,
                $"No published NativeAOT runtime was found for {target.Rid}. Build it with ./build.sh aot (it publishes into Bin/publish/runtime for the operating system it runs on; for another platform build it there, or take the CI artifact weft-{target.Rid}), "
                    + "or choose the folder of a published runtime.",
                ExportCheckAction.ChooseRuntime)];
        }

        if (Directory.Exists(candidate) && File.Exists(Path.Combine(candidate, RuntimeFolder.ProgramName + ".dll")))
        {
            return [new ExportCheck(
                ExportCheckLevel.Error,
                $"{candidate} is the development build of the runtime (it needs .NET installed), not the NativeAOT runtime a shipped game is made from. Build the right one with ./build.sh aot, or choose its folder.",
                ExportCheckAction.ChooseRuntime)];
        }

        try
        {
            folder = RuntimeFolder.Resolve(candidate, target);
            return [];
        }
        catch (ExportException e)
        {
            return [new ExportCheck(ExportCheckLevel.Error, e.Message + " (./build.sh aot builds a runtime.)", ExportCheckAction.ChooseRuntime)];
        }
    }

    /// <summary><paramref name="path"/> is <paramref name="folder"/> or inside it (both full, without a trailing separator).</summary>
    private static bool IsInside(string path, string folder) =>
        string.Equals(path, folder, Comparison) || path.StartsWith(folder + Path.DirectorySeparatorChar, Comparison);

}
