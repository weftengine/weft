using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Weft.Export;

/// <summary>What an entry of an <see cref="ExportRecord"/> is.</summary>
public enum ExportEntryKind
{
    /// <summary>A regular file.</summary>
    File,

    /// <summary>A folder.</summary>
    Folder,
}

/// <summary>One file or folder an export made.</summary>
/// <param name="Kind">File or folder.</param>
/// <param name="Path">Relative to the output folder, with <c>/</c>.</param>
/// <param name="Size">The size of a file in bytes when the export finished writing it; -1 when it is not known (a file that was planned and may not exist, or a folder).</param>
public readonly record struct ExportEntry(ExportEntryKind Kind, string Path, long Size);

/// <summary>
/// The record an export keeps in its output folder, in the file <see cref="GameExporter.MarkerFile"/>: the <b>ownership</b> of what is in the folder. A later export may delete what an earlier one made, and only that: it
/// deletes the entries this record lists, one by one, and refuses a folder whose record does not parse or whose content is not all listed in it. A file named <c>.weft-export</c> that someone else made (or that was copied into
/// a folder of personal files) is therefore never a licence to empty a folder.
/// <para>
/// The record is plain text, one line each: the version line <c>weft-export 2</c>, <c>id</c> (a random number of this export), <c>engine</c> (the engine's version), <c>target</c> (the platform), <c>state</c>
/// (<c>unfinished</c> while the export runs, was cancelled or failed; <c>finished</c> after it), then one <c>folder</c> line (<c>folder</c>, a tab, the path) or <c>file</c> line (<c>file</c>, a tab, the size, a tab,
/// the path) per entry, and the line <c>end</c>. Paths are relative to the folder, with <c>/</c>; a name with a tab, a line break or another control character is not listed (the folder is then refused: it holds something
/// the record does not list). Version 1 was a line of free text: it does not parse, so a folder with it is not an earlier export.
/// </para>
/// </summary>
public sealed class ExportRecord
{
    /// <summary>The version of the record's format; the first line of the file says it.</summary>
    public const int Version = 2;

    /// <summary>The most bytes of a record that are read: a hostile file does not make the editor read gigabytes.</summary>
    public const int MaxBytes = 16 * 1024 * 1024;

    /// <summary>The most entries a record has.</summary>
    public const int MaxEntries = 200_000;

    /// <summary>The longest path of an entry.</summary>
    public const int MaxPathLength = 1024;

    private const string Header = "weft-export";
    private const string Unfinished = "unfinished";
    private const string Finished = "finished";
    private const string End = "end";

    /// <summary>Makes a record.</summary>
    /// <param name="id">The export's number: 32 hexadecimal digits.</param>
    /// <param name="engine">The engine's version.</param>
    /// <param name="target">The platform's runtime identifier.</param>
    /// <param name="finished">The export ended.</param>
    /// <param name="entries">What it made.</param>
    public ExportRecord(string id, string engine, string target, bool finished, IReadOnlyList<ExportEntry> entries)
    {
        Id = id;
        Engine = engine;
        Target = target;
        IsFinished = finished;
        Entries = entries;
    }

    /// <summary>The number of the export that wrote the record (32 lower-case hexadecimal digits).</summary>
    public string Id { get; }

    /// <summary>The version of the engine that exported.</summary>
    public string Engine { get; }

    /// <summary>The platform the export was for (<c>linux-x64</c>).</summary>
    public string Target { get; }

    /// <summary>The export ended; false while it runs, and after it was cancelled or failed.</summary>
    public bool IsFinished { get; }

    /// <summary>The files and folders the export made.</summary>
    public IReadOnlyList<ExportEntry> Entries { get; }

    /// <summary>A new random number for an export.</summary>
    public static string NewId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    /// <summary>The record as the text that is written to the marker file.</summary>
    public string ToText()
    {
        var text = new StringBuilder();
        text.Append(Header).Append(' ').Append(Version.ToString(CultureInfo.InvariantCulture)).Append('\n');
        text.Append("id ").Append(Id).Append('\n');
        text.Append("engine ").Append(Engine).Append('\n');
        text.Append("target ").Append(Target).Append('\n');
        text.Append("state ").Append(IsFinished ? Finished : Unfinished).Append('\n');
        foreach (ExportEntry entry in Entries.Where(e => e.Kind == ExportEntryKind.Folder))
        {
            text.Append("folder\t").Append(entry.Path).Append('\n');
        }

        foreach (ExportEntry entry in Entries.Where(e => e.Kind == ExportEntryKind.File))
        {
            text.Append("file\t").Append(entry.Size.ToString(CultureInfo.InvariantCulture)).Append('\t').Append(entry.Path).Append('\n');
        }

        text.Append(End).Append('\n');
        return text.ToString();
    }

    /// <summary>Reads a record. Nothing in <paramref name="text"/> is trusted: it may be anything.</summary>
    /// <param name="text">The content of the marker file.</param>
    /// <param name="record">The record, when it parses.</param>
    /// <param name="problem">What is wrong with the text, when it does not parse.</param>
    public static bool TryParse(string? text, out ExportRecord? record, out string? problem)
    {
        record = null;
        problem = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            problem = "it is empty";
            return false;
        }

        if (text.Length > MaxBytes)
        {
            problem = "it is too big";
            return false;
        }

        string[] lines = text.Split('\n');
        int next = 0;
        string Line() => next < lines.Length ? lines[next++].TrimEnd('\r') : "";
        string first = Line();
        if (!first.StartsWith(Header + " ", StringComparison.Ordinal) || !int.TryParse(first.AsSpan(Header.Length + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int version))
        {
            problem = "it is not in the format of a record (an older version of the engine, or another program, wrote it)";
            return false;
        }

        if (version != Version)
        {
            problem = $"it is version {version} of the format and this engine reads version {Version}";
            return false;
        }

        if (!Field(Line(), "id", out string id) || id.Length != 32 || !id.All(static c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f'))
        {
            problem = "it has no valid id";
            return false;
        }

        if (!Field(Line(), "engine", out string engine) || !Plain(engine, 64))
        {
            problem = "it has no valid engine version";
            return false;
        }

        if (!Field(Line(), "target", out string target) || !Plain(target, 64))
        {
            problem = "it has no valid target";
            return false;
        }

        if (!Field(Line(), "state", out string state) || (state != Unfinished && state != Finished))
        {
            problem = "it has no valid state";
            return false;
        }

        var entries = new List<ExportEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool ended = false;
        while (next < lines.Length)
        {
            string line = Line();
            if (line == End)
            {
                ended = true;
                break;
            }

            if (entries.Count >= MaxEntries)
            {
                problem = "it lists too many entries";
                return false;
            }

            string[] parts = line.Split('\t');
            ExportEntry entry;
            if (parts is ["folder", string folder])
            {
                entry = new ExportEntry(ExportEntryKind.Folder, folder, -1);
            }
            else if (parts is ["file", string size, string path] && long.TryParse(size, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long length) && length >= -1)
            {
                entry = new ExportEntry(ExportEntryKind.File, path, length);
            }
            else
            {
                problem = "it has a line that is not an entry";
                return false;
            }

            if (!ValidPath(entry.Path))
            {
                problem = "it lists a path that is not inside the folder";
                return false;
            }

            if (!seen.Add(entry.Path))
            {
                problem = "it lists a path twice";
                return false;
            }

            entries.Add(entry);
        }

        if (!ended || lines.Skip(next).Any(l => l.Trim().Length > 0))
        {
            problem = "it is cut short, or has more after its end";
            return false;
        }

        var folders = new HashSet<string>(entries.Where(e => e.Kind == ExportEntryKind.Folder).Select(e => e.Path), StringComparer.OrdinalIgnoreCase);
        foreach (ExportEntry entry in entries)
        {
            int slash = entry.Path.LastIndexOf('/');
            if (slash > 0 && !folders.Contains(entry.Path[..slash]))
            {
                problem = "it lists an entry whose folder it does not list";
                return false;
            }
        }

        record = new ExportRecord(id, engine, target, state == Finished, entries);
        return true;
    }

    /// <summary>Whether <paramref name="path"/> may be an entry: relative, with <c>/</c>, no <c>.</c> or <c>..</c> part, no empty part, no control character, no drive or stream colon, and not the marker file.</summary>
    internal static bool ValidPath(string path)
    {
        if (path.Length == 0 || path.Length > MaxPathLength || path[0] == '/' || path[^1] == '/' || path.Contains('\\') || path.Contains(':'))
        {
            return false;
        }

        if (!Plain(path, MaxPathLength))
        {
            return false;
        }

        if (string.Equals(path, GameExporter.MarkerFile, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        foreach (string part in path.Split('/'))
        {
            if (part.Length == 0 || part is "." or "..")
            {
                return false;
            }
        }

        return true;
    }

    private static bool Plain(string text, int max)
    {
        if (text.Length == 0 || text.Length > max)
        {
            return false;
        }

        foreach (char c in text)
        {
            if (c < ' ' || c == '\u007f')
            {
                return false;
            }
        }

        return true;
    }

    private static bool Field(string line, string name, out string value)
    {
        value = "";
        if (!line.StartsWith(name + " ", StringComparison.Ordinal))
        {
            return false;
        }

        value = line[(name.Length + 1)..];
        return true;
    }
}
