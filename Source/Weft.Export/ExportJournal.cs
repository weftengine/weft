using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Weft.Export;

/// <summary>
/// Keeps the <see cref="ExportRecord"/> of an export that is being made: written unfinished when the export starts (so that a record is always there to say what the folder is), brought up to date as the export goes
/// (what it is about to write is planned, and what it has written is looked up on the disk), and written finished when the export ends. When the export fails or is cancelled the record is written unfinished with what is
/// in the folder then, so that the next export replaces exactly that. A process that is killed leaves what the last write listed: what it made after that is not listed, and the next export refuses the folder (it
/// has to be emptied by hand).
/// </summary>
internal sealed class ExportJournal
{
    private readonly string _output;
    private readonly string _target;
    private readonly string _id = ExportRecord.NewId();
    private readonly List<ExportEntry> _planned = [];

    public ExportJournal(string output, string target)
    {
        _output = Path.TrimEndingDirectorySeparator(Path.GetFullPath(output));
        _target = target;
    }

    /// <summary>Writes the first record: unfinished, listing nothing yet.</summary>
    public void Begin() => Write(finished: false, []);

    /// <summary>Lists what the export is about to make, so that a record written before it is made already says it is the export's. The paths are full and inside the output folder; the folders above them are listed too.</summary>
    public void Plan(IEnumerable<string> files)
    {
        var folders = new HashSet<string>(StringComparer.Ordinal);
        foreach (string file in files)
        {
            string relative = Path.GetRelativePath(_output, file).Replace('\\', '/');
            if (!ExportRecord.ValidPath(relative))
            {
                continue;
            }

            _planned.Add(new ExportEntry(ExportEntryKind.File, relative, -1));
            for (int slash = relative.IndexOf('/', StringComparison.Ordinal); slash > 0; slash = relative.IndexOf('/', slash + 1))
            {
                if (folders.Add(relative[..slash]))
                {
                    _planned.Add(new ExportEntry(ExportEntryKind.Folder, relative[..slash], -1));
                }
            }
        }

        Save();
    }

    /// <summary>Writes the record of what is in the folder now, plus what was planned and is not there yet; the export is not over.</summary>
    public void Save() => Write(finished: false, Plus(ExportFolder.Snapshot(_output)));

    /// <summary>Writes the record of the finished export: what is in the folder.</summary>
    public void Finish() => Write(finished: true, ExportFolder.Snapshot(_output));

    /// <summary>Writes the record of an export that stopped, without ever failing: the exception that stopped it is the one to report.</summary>
    public void SaveAfterFailure()
    {
        try
        {
            Save();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The record that was written last stays; the folder is then refused by the next export, which says so.
        }
    }

    private List<ExportEntry> Plus(List<ExportEntry> found)
    {
        var known = new HashSet<string>(found.Select(e => e.Path), OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        foreach (ExportEntry entry in _planned)
        {
            if (known.Add(entry.Path))
            {
                found.Add(entry);
            }
        }

        return found;
    }

    private void Write(bool finished, IReadOnlyList<ExportEntry> entries)
    {
        var record = new ExportRecord(_id, Weft.Core.EngineVersion.Text, _target, finished, entries);
        File.WriteAllText(Path.Combine(_output, GameExporter.MarkerFile), record.ToText(), new UTF8Encoding(false));
    }
}
