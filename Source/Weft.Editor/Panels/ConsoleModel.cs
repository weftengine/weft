using System;
using System.Collections.Generic;
using Weft.Core.Logging;

namespace Weft.Editor.Panels;

/// <summary>A line of the console: a message, and how many times in a row it came when repeats are put together.</summary>
/// <param name="Entry">The message; of repeats the last one.</param>
/// <param name="Count">How many times it came.</param>
public readonly record struct ConsoleLine(LogEntry Entry, int Count)
{
    /// <summary>The first line of the message, which is what the list shows.</summary>
    public string FirstLine
    {
        get
        {
            int end = Entry.Message.AsSpan().IndexOfAny('\r', '\n');
            return end < 0 ? Entry.Message : Entry.Message[..end];
        }
    }

    /// <summary>The whole of it as text, for the clipboard.</summary>
    public string Text => $"{Entry.Time:HH:mm:ss} [{Entry.Category}] {Entry.Message}";
}

/// <summary>What the console shows of the log: which messages pass the filters, how many there are of each kind, and what is selected. It reads the log only when that or a filter has changed.</summary>
/// <param name="log">The log.</param>
public sealed class ConsoleModel(EditorLog log)
{
    private readonly List<ConsoleLine> _lines = [];
    private readonly SortedSet<int> _selected = [];
    private long _version = -1;
    private bool _stale = true;
    private bool _infos = true;
    private bool _warnings = true;
    private bool _errors = true;
    private bool _details;
    private bool _collapse;
    private string _filter = "";

    /// <summary>The messages that pass the filters, the oldest first.</summary>
    public IReadOnlyList<ConsoleLine> Lines => _lines;

    /// <summary>How many messages there are, whatever the filters let pass.</summary>
    public int InfoCount { get; private set; }

    /// <inheritdoc cref="InfoCount"/>
    public int WarningCount { get; private set; }

    /// <inheritdoc cref="InfoCount"/>
    public int ErrorCount { get; private set; }

    /// <inheritdoc cref="InfoCount"/>
    public int DetailCount { get; private set; }

    /// <summary>Shows the messages.</summary>
    public bool Infos { get => _infos; set => Set(ref _infos, value); }

    /// <summary>Shows the warnings.</summary>
    public bool Warnings { get => _warnings; set => Set(ref _warnings, value); }

    /// <summary>Shows the errors.</summary>
    public bool Errors { get => _errors; set => Set(ref _errors, value); }

    /// <summary>Shows what is written for whoever debugs the engine (the levels Debug and Trace).</summary>
    public bool Details { get => _details; set => Set(ref _details, value); }

    /// <summary>Puts a message that comes several times in a row on one line, with how many times it came.</summary>
    public bool Collapse { get => _collapse; set => Set(ref _collapse, value); }

    /// <summary>Only messages with this in their text or their category are shown.</summary>
    public string Filter
    {
        get => _filter;
        set
        {
            if (_filter != value)
            {
                _filter = value;
                _stale = true;
            }
        }
    }

    /// <summary>The selected lines, by their index in <see cref="Lines"/>.</summary>
    public IReadOnlyCollection<int> Selected => _selected;

    /// <summary>The line at <paramref name="index"/> is selected.</summary>
    public bool IsSelected(int index) => _selected.Contains(index);

    /// <summary>The line that was selected last, which is where a range starts; -1 for none.</summary>
    public int Active { get; private set; } = -1;

    /// <summary>Reads the log when it or a filter changed. True when there are new lines.</summary>
    public bool Update()
    {
        long version = log.Version;
        if (version == _version && !_stale)
        {
            return false;
        }

        bool filtered = _stale;
        _version = version;
        _stale = false;
        LogEntry? active = Active >= 0 && Active < _lines.Count ? _lines[Active].Entry : null;
        bool several = _selected.Count > 1;
        _lines.Clear();
        (InfoCount, WarningCount, ErrorCount, DetailCount) = (0, 0, 0, 0);
        string filter = _filter.Trim();
        foreach (LogEntry entry in log.Entries())
        {
            bool shown;
            switch (entry.Level)
            {
                case >= LogLevel.Error:
                    ErrorCount++;
                    shown = _errors;
                    break;
                case LogLevel.Warning:
                    WarningCount++;
                    shown = _warnings;
                    break;
                case LogLevel.Information:
                    InfoCount++;
                    shown = _infos;
                    break;
                default:
                    DetailCount++;
                    shown = _details;
                    break;
            }

            if (!shown || (filter.Length > 0 && !entry.Message.Contains(filter, StringComparison.OrdinalIgnoreCase) && !entry.Category.Contains(filter, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (_collapse && _lines.Count > 0 && _lines[^1] is { } last && last.Entry.Level == entry.Level && last.Entry.Category == entry.Category && last.Entry.Message == entry.Message)
            {
                _lines[^1] = new ConsoleLine(entry, last.Count + 1);
                continue;
            }

            _lines.Add(new ConsoleLine(entry, 1));
        }

        // The oldest lines go when the log is full, and a filter moves them all: the line that was read stays selected wherever it is now, a range only while nothing moved.
        int now = active is { } kept ? _lines.FindLastIndex(line => line.Entry == kept) : -1;
        if (now != Active || filtered || !several)
        {
            _selected.Clear();
            Active = now;
            if (now >= 0)
            {
                _ = _selected.Add(now);
            }
        }

        return true;
    }

    /// <summary>Selects a line: alone, with <paramref name="toggle"/> beside the others (or no more), with <paramref name="range"/> all from the last one to it.</summary>
    public void Select(int index, bool toggle = false, bool range = false)
    {
        if (index < 0 || index >= _lines.Count)
        {
            return;
        }

        if (range && Active >= 0)
        {
            _selected.Clear();
            for (int i = Math.Min(Active, index); i <= Math.Max(Active, index); i++)
            {
                _ = _selected.Add(i);
            }

            return; // the range goes on from where it started
        }

        if (toggle)
        {
            if (!_selected.Remove(index))
            {
                _ = _selected.Add(index);
            }
        }
        else
        {
            _selected.Clear();
            _ = _selected.Add(index);
        }

        Active = index;
    }

    /// <summary>Selects every line.</summary>
    public void SelectAll()
    {
        for (int i = 0; i < _lines.Count; i++)
        {
            _ = _selected.Add(i);
        }

        Active = _lines.Count - 1;
    }

    /// <summary>The selected lines as text, one under the other.</summary>
    public string SelectedText()
    {
        var text = new System.Text.StringBuilder();
        foreach (int index in _selected)
        {
            _ = text.Append(text.Length > 0 ? "\n" : "").Append(_lines[index].Text);
        }

        return text.ToString();
    }

    private void Set(ref bool field, bool value)
    {
        if (field != value)
        {
            field = value;
            _stale = true;
        }
    }
}

/// <summary>The lines that were typed into the console, for the arrow keys: up goes to older ones, down back to what was being typed.</summary>
public sealed class CommandHistory
{
    /// <summary>How many are kept.</summary>
    public const int Capacity = 100;

    private readonly List<string> _lines = [];
    private int _at;
    private string _typed = "";

    /// <summary>Notes a line that was run. The same one twice in a row is kept once.</summary>
    public void Add(string line)
    {
        if (_lines.Count == 0 || _lines[^1] != line)
        {
            _lines.Add(line);
            if (_lines.Count > Capacity)
            {
                _lines.RemoveAt(0);
            }
        }

        _at = _lines.Count;
        _typed = "";
    }

    /// <summary>The line before the one shown, which is <paramref name="current"/>; null when there is none.</summary>
    public string? Older(string current)
    {
        if (_at == 0)
        {
            return null;
        }

        if (_at == _lines.Count)
        {
            _typed = current;
        }

        return _lines[--_at];
    }

    /// <summary>The line after the one shown, at the end what was being typed; null when there is none.</summary>
    public string? Newer()
    {
        if (_at >= _lines.Count)
        {
            return null;
        }

        _at++;
        return _at == _lines.Count ? _typed : _lines[_at];
    }
}
