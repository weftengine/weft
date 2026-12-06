using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Weft.Export;

/// <summary>What an output folder is, as far as an export is concerned.</summary>
public enum ExportFolderKind
{
    /// <summary>It does not exist or is empty: an export makes it.</summary>
    Empty,

    /// <summary>It holds an earlier export, and nothing else: its record parses and lists everything in the folder. An export deletes what the record lists.</summary>
    Earlier,

    /// <summary>It cannot be used: it is a file, it cannot be read, or it holds something that is not an earlier export's. <see cref="ExportFolderState.Problem"/> says what.</summary>
    Refused,
}

/// <summary>What <see cref="ExportFolder.Inspect"/> found.</summary>
/// <param name="Kind">What the folder is.</param>
/// <param name="Problem">Why the folder is refused, in a sentence that names it; null unless <paramref name="Kind"/> is <see cref="ExportFolderKind.Refused"/>.</param>
/// <param name="Record">The record of the earlier export; null unless <paramref name="Kind"/> is <see cref="ExportFolderKind.Earlier"/>.</param>
public sealed record ExportFolderState(ExportFolderKind Kind, string? Problem, ExportRecord? Record);

/// <summary>
/// The rules for an output folder that is not empty. An export only ever deletes what the record of an earlier export lists (<see cref="ExportRecord"/>), and only after it has checked that the folder holds nothing
/// else: the record parses, every file and folder in the folder is listed, each is of the kind the record says (a listed file is not a folder), and no file's size differs from the one recorded. Links (symbolic links,
/// junctions: anything with a reparse point) are never listed and never followed: one in the folder refuses it. A folder that does not pass is not touched: the person chooses another or empties it by hand.
/// </summary>
public static class ExportFolder
{
    private static StringComparison Comparison => OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    private static StringComparer Comparer => OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    private static readonly EnumerationOptions s_everything = new() { AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = false, ReturnSpecialDirectories = false };

    /// <summary>Looks at a folder an export would go into, and changes nothing. A folder that cannot be examined is refused.</summary>
    /// <param name="folder">The output folder.</param>
    public static ExportFolderState Inspect(string folder)
    {
        string full;
        try
        {
            full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            if (File.Exists(full))
            {
                return Refuse($"{full} is a file.");
            }

            if (!Directory.Exists(full))
            {
                return new ExportFolderState(ExportFolderKind.Empty, null, null);
            }

            var root = new DirectoryInfo(full);
            if (!root.EnumerateFileSystemInfos("*", s_everything).Any())
            {
                return new ExportFolderState(ExportFolderKind.Empty, null, null);
            }

            return InspectNotEmpty(full);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Refuse($"{folder} cannot be examined: {e.Message}");
        }
    }

    /// <summary>
    /// Empties the output folder of an earlier export: checks it again (<see cref="Inspect"/>, now, not the check the editor made some time ago) and deletes the entries of its record, files first, then the folders that are
    /// then empty, and the record last (so that a clearing that is interrupted leaves a record that still holds). Before each deletion it checks that the path is inside the folder and that none of its parts is a link. A
    /// folder that is empty or does not exist is left as it is.
    /// </summary>
    /// <param name="folder">The output folder.</param>
    /// <returns>How many files and folders were deleted.</returns>
    /// <exception cref="ExportException">The folder is refused, or it changed while it was cleared (something was put in it, or an entry became a link).</exception>
    public static int Clear(string folder)
    {
        ExportFolderState state = Inspect(folder);
        if (state.Kind == ExportFolderKind.Refused)
        {
            throw new ExportException(state.Problem!);
        }

        if (state.Kind == ExportFolderKind.Empty)
        {
            return 0;
        }

        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        ExportRecord record = state.Record!;
        int deleted = 0;
        try
        {
            foreach (ExportEntry file in record.Entries.Where(e => e.Kind == ExportEntryKind.File))
            {
                if (DeleteEntry(root, file, folder: false))
                {
                    deleted++;
                }
            }

            // The deepest first: a folder is deleted only when what it held is gone.
            foreach (ExportEntry directory in record.Entries.Where(e => e.Kind == ExportEntryKind.Folder).OrderByDescending(e => e.Path.Count(static c => c == '/')).ThenBy(e => e.Path, StringComparer.Ordinal))
            {
                if (DeleteEntry(root, directory, folder: true))
                {
                    deleted++;
                }
            }

            string marker = Path.Combine(root, GameExporter.MarkerFile);
            RequireNoLink(marker);
            DeleteFile(marker);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new ExportException($"{root} could not be emptied: {e.Message}", e);
        }

        return deleted;
    }

    /// <summary>
    /// <paramref name="fullPath"/> with the links of its existing parts resolved; parts that do not exist stay as they are. A chain of links deeper than 16 is given up on, and the path comes back as it was. The export checks
    /// that its output and the game are not one inside the other by these paths, so that a link does not hide it.
    /// </summary>
    /// <param name="fullPath">A full path.</param>
    public static string RealPath(string fullPath) => RealPath(fullPath, 0);

    private static string RealPath(string fullPath, int depth)
    {
        if (depth > 16)
        {
            return fullPath;
        }

        string root = Path.GetPathRoot(fullPath) ?? "";
        string current = root;
        string[] parts = fullPath[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        foreach (string part in parts)
        {
            string next = Path.Combine(current, part);
            try
            {
                FileSystemInfo info = Directory.Exists(next) ? new DirectoryInfo(next) : new FileInfo(next);
                if (info.LinkTarget is not null && info.ResolveLinkTarget(returnFinalTarget: true) is { } target)
                {
                    next = RealPath(target.FullName, depth + 1);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // A part that cannot be inspected stays as it is.
            }

            current = next;
        }

        return current;
    }

    /// <summary>The record of what is in <paramref name="output"/> now: every folder and file, never following a link (a link is left out, so that the record does not list it). Names the record cannot hold are left out too.</summary>
    internal static List<ExportEntry> Snapshot(string output)
    {
        var entries = new List<ExportEntry>();
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(output));
        var pending = new Stack<(DirectoryInfo Directory, string Prefix)>();
        pending.Push((new DirectoryInfo(root), ""));
        while (pending.Count > 0)
        {
            (DirectoryInfo directory, string prefix) = pending.Pop();
            foreach (FileSystemInfo child in directory.EnumerateFileSystemInfos("*", s_everything))
            {
                string relative = prefix + child.Name;
                if (relative == GameExporter.MarkerFile || child.Attributes.HasFlag(FileAttributes.ReparsePoint) || !ExportRecord.ValidPath(relative))
                {
                    continue;
                }

                if (child is DirectoryInfo sub)
                {
                    entries.Add(new ExportEntry(ExportEntryKind.Folder, relative, -1));
                    pending.Push((sub, relative + "/"));
                }
                else if (child is FileInfo file)
                {
                    entries.Add(new ExportEntry(ExportEntryKind.File, relative, file.Length));
                }
            }
        }

        return entries;
    }

    private static ExportFolderState Refuse(string problem) => new(ExportFolderKind.Refused, problem, null);

    private static ExportFolderState InspectNotEmpty(string full)
    {
        string choose = "Choose an empty folder, or empty this one by hand: nothing of yours is deleted.";
        string marker = Path.Combine(full, GameExporter.MarkerFile);
        FileSystemInfo? markerInfo = Directory.Exists(marker) ? new DirectoryInfo(marker) : File.Exists(marker) || IsLink(marker) ? new FileInfo(marker) : null;
        if (markerInfo is null)
        {
            return Refuse($"{full} is not empty and is not an earlier export (it has no {GameExporter.MarkerFile}). {choose}");
        }

        if (markerInfo is not FileInfo markerFile || markerInfo.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            return Refuse($"{full} is not empty and its {GameExporter.MarkerFile} is not a plain file, so it is not the record of an earlier export. {choose}");
        }

        if (markerFile.Length > ExportRecord.MaxBytes)
        {
            return Refuse($"{full} is not empty and its {GameExporter.MarkerFile} is too big to be the record of an earlier export. {choose}");
        }

        string text;
        try
        {
            text = File.ReadAllText(marker, new UTF8Encoding(false, throwOnInvalidBytes: false));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Refuse($"{full} is not empty and its {GameExporter.MarkerFile} cannot be read ({e.Message}). {choose}");
        }

        if (!ExportRecord.TryParse(text, out ExportRecord? record, out string? problem))
        {
            return Refuse($"{full} is not empty and its {GameExporter.MarkerFile} is not the record of an earlier export: {problem}. {choose}");
        }

        List<string> foreign = FindForeign(full, record!);
        return foreign.Count == 0
            ? new ExportFolderState(ExportFolderKind.Earlier, null, record)
            : Refuse($"{full} holds {string.Join(", ", foreign)}{(foreign.Count >= MaxReported ? " and more" : "")}, which the earlier export there did not make. {choose}");
    }

    private const int MaxReported = 5;

    /// <summary>The first things in the folder (up to <see cref="MaxReported"/>) that the record does not account for, described, in name order; none when the record lists everything that is there. The walk does not go into what it reports.</summary>
    private static List<string> FindForeign(string root, ExportRecord record)
    {
        var found = new List<string>();
        var listed = new Dictionary<string, ExportEntry>(Comparer);
        foreach (ExportEntry entry in record.Entries)
        {
            listed[entry.Path] = entry;
        }

        var pending = new Stack<(DirectoryInfo Directory, string Prefix)>();
        pending.Push((new DirectoryInfo(root), ""));
        while (pending.Count > 0)
        {
            (DirectoryInfo directory, string prefix) = pending.Pop();
            foreach (FileSystemInfo child in directory.EnumerateFileSystemInfos("*", s_everything))
            {
                if (found.Count >= MaxReported)
                {
                    pending.Clear();
                    break;
                }

                string relative = prefix + child.Name;
                if (prefix.Length == 0 && string.Equals(child.Name, GameExporter.MarkerFile, Comparison))
                {
                    continue;
                }

                if (child.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    found.Add($"a link ('{relative}')");
                    continue;
                }

                if (!listed.TryGetValue(relative, out ExportEntry entry))
                {
                    found.Add($"'{relative}'");
                    continue;
                }

                if (child is DirectoryInfo sub)
                {
                    if (entry.Kind != ExportEntryKind.Folder)
                    {
                        found.Add($"a folder '{relative}' where the record has a file");
                        continue;
                    }

                    pending.Push((sub, relative + "/"));
                }
                else if (entry.Kind != ExportEntryKind.File)
                {
                    found.Add($"a file '{relative}' where the record has a folder");
                }
                else if (entry.Size >= 0 && child is FileInfo file && file.Length != entry.Size)
                {
                    found.Add($"'{relative}' (changed since the export made it)");
                }
            }
        }

        found.Sort(StringComparer.Ordinal);
        return found;
    }

    /// <summary>Deletes one entry of the record, after checking again that it is inside <paramref name="root"/> and that neither it nor a part of its path is a link. False when it is not there.</summary>
    internal static bool DeleteEntry(string root, ExportEntry entry, bool folder)
    {
        string path = Path.GetFullPath(Path.Combine(root, entry.Path.Replace('/', Path.DirectorySeparatorChar)));
        if (!path.StartsWith(root + Path.DirectorySeparatorChar, Comparison))
        {
            throw new ExportException($"{entry.Path} is not inside {root}: nothing is deleted.");
        }

        // Every part of the path below the root is a real folder: not a link that was put there since the folder was looked at.
        string current = root;
        string[] parts = entry.Path.Split('/');
        for (int i = 0; i < parts.Length - 1; i++)
        {
            current = Path.Combine(current, parts[i]);
            if (!Exists(current, out FileAttributes parent))
            {
                return false;   // the folder is gone, and what it held with it
            }

            if (parent.HasFlag(FileAttributes.ReparsePoint) || !parent.HasFlag(FileAttributes.Directory))
            {
                throw new ExportException($"{current} changed while {root} was emptied (it is a link, or not a folder): nothing more is deleted.");
            }
        }

        if (!Exists(path, out FileAttributes attributes))
        {
            return false;
        }

        if (attributes.HasFlag(FileAttributes.ReparsePoint) || attributes.HasFlag(FileAttributes.Directory) != folder)
        {
            throw new ExportException($"{path} changed while {root} was emptied (it is a link, or not what the record says): nothing more is deleted.");
        }

        if (folder)
        {
            try
            {
                Directory.Delete(path, recursive: false);
            }
            catch (IOException) when (Directory.EnumerateFileSystemEntries(path).Any())
            {
                throw new ExportException($"{path} holds something the export did not make (it appeared while {root} was emptied): it is left, and so is the rest.");
            }
        }
        else
        {
            DeleteFile(path);
        }

        return true;
    }

    private static void DeleteFile(string path)
    {
        if (Exists(path, out FileAttributes attributes) && attributes.HasFlag(FileAttributes.ReadOnly))
        {
            File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);   // Windows refuses to delete a read-only file
        }

        File.Delete(path);
    }

    private static void RequireNoLink(string path)
    {
        if (Exists(path, out FileAttributes attributes) && (attributes.HasFlag(FileAttributes.ReparsePoint) || attributes.HasFlag(FileAttributes.Directory)))
        {
            throw new ExportException($"{path} changed while its folder was emptied (it is a link, or a folder): it is left.");
        }
    }

    private static bool IsLink(string path) => Exists(path, out FileAttributes attributes) && attributes.HasFlag(FileAttributes.ReparsePoint);

    /// <summary>Whether something is at <paramref name="path"/> (a link counts, whether or not it leads anywhere); its attributes are those of the entry itself, never of what a link points to.</summary>
    private static bool Exists(string path, out FileAttributes attributes)
    {
        try
        {
            attributes = File.GetAttributes(path);
            return true;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            attributes = 0;
            return false;
        }
    }
}
