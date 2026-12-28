using System;
using System.Linq;
using Weft.Core.Logging;
using Weft.Editor.Panels;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>What the console shows of the log, and the lines that were typed into it, without a window.</summary>
public sealed class ConsoleModelTests
{
    private readonly EditorLog _log = new() { EchoToConsole = false };
    private readonly ConsoleModel _model;
    private int _seconds;

    public ConsoleModelTests() => _model = new ConsoleModel(_log);

    private void Write(LogLevel level, string message, string category = "Game") => _log.Write(new LogEntry(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero).AddSeconds(_seconds++), level, category, message));

    private string[] Shown()
    {
        _ = _model.Update();
        return [.. _model.Lines.Select(l => l.Entry.Message)];
    }

    [Fact]
    public void EveryKindIsCountedWhateverIsShown()
    {
        Write(LogLevel.Information, "hello");
        Write(LogLevel.Warning, "careful");
        Write(LogLevel.Error, "broken");
        Write(LogLevel.Error, "gone");
        Write(LogLevel.Debug, "inner");
        Assert.Equal(["hello", "careful", "broken", "gone"], Shown());   // what is for whoever debugs the engine is asked for

        _model.Infos = _model.Errors = false;
        _model.Details = true;
        Assert.Equal(["careful", "inner"], Shown());
        Assert.Equal((1, 1, 2, 1), (_model.InfoCount, _model.WarningCount, _model.ErrorCount, _model.DetailCount));
    }

    [Fact]
    public void TheFilterLooksAtTheTextAndTheCategory()
    {
        Write(LogLevel.Information, "a fox ran");
        Write(LogLevel.Information, "saved", "Foxes");
        Write(LogLevel.Information, "saved", "Editor");
        _model.Filter = " FOX ";
        Assert.Equal(["a fox ran", "saved"], Shown());
    }

    [Fact]
    public void TheLogIsReadOnlyWhenSomethingChanged()
    {
        Write(LogLevel.Information, "one");
        Assert.True(_model.Update());
        Assert.False(_model.Update());
        _model.Infos = true;   // it was
        Assert.False(_model.Update());
        _model.Warnings = false;
        Assert.True(_model.Update());
        _log.Clear();
        Assert.True(_model.Update());
        Assert.Empty(_model.Lines);
        Assert.Equal(0, _model.InfoCount);
    }

    [Fact]
    public void RepeatsInARowAreOneLineWithTheirCount()
    {
        foreach (string message in new[] { "tick", "tick", "tock", "tick" })
        {
            Write(LogLevel.Information, message);
        }

        Write(LogLevel.Warning, "tick");
        _model.Collapse = true;
        _ = _model.Update();
        Assert.Equal([("tick", 2), ("tock", 1), ("tick", 1), ("tick", 1)], _model.Lines.Select(l => (l.Entry.Message, l.Count)));
        Assert.Equal(1, _model.Lines[0].Entry.Time.Second);   // when it came last
    }

    [Fact]
    public void LinesAreSelectedAloneBesideOthersAndAsARange()
    {
        foreach (string message in new[] { "a", "b", "c", "d" })
        {
            Write(LogLevel.Information, message);
        }

        _ = _model.Update();
        _model.Select(1);
        _model.Select(3, toggle: true);
        Assert.Equal([1, 3], _model.Selected);
        _model.Select(1, toggle: true);
        Assert.Equal([3], _model.Selected);
        _model.Select(2);
        _model.Select(0, range: true);
        Assert.Equal([0, 1, 2], _model.Selected);
        _model.Select(3, range: true);
        Assert.Equal([2, 3], _model.Selected);
        _model.Select(9);
        Assert.Equal([2, 3], _model.Selected);
        Assert.Equal("12:00:02 [Game] c\n12:00:03 [Game] d", _model.SelectedText());
        _model.SelectAll();
        Assert.Equal(4, _model.Selected.Count);
    }

    [Fact]
    public void TheSelectedLineIsTheSameMessageAfterTheListMoved()
    {
        _log.Capacity = 3;
        Write(LogLevel.Information, "a");
        Write(LogLevel.Warning, "b");
        Write(LogLevel.Information, "c");
        _ = _model.Update();
        _model.Select(1);

        Write(LogLevel.Information, "d");   // the oldest one goes
        _ = _model.Update();
        Assert.Equal("b", _model.Lines[_model.Active].Entry.Message);
        Assert.Equal([0], _model.Selected);

        _model.Infos = false;
        _ = _model.Update();
        Assert.Equal([0], _model.Selected);
        _model.Warnings = false;
        _ = _model.Update();
        Assert.Equal(-1, _model.Active);
        Assert.Empty(_model.Selected);
    }

    [Fact]
    public void AMessageOfSeveralLinesShowsItsFirst()
    {
        Assert.Equal("failed", new ConsoleLine(new LogEntry(default, LogLevel.Error, "Luau", "failed\r\n  at main.luau:3"), 1).FirstLine);
        Assert.Equal("failed", new ConsoleLine(new LogEntry(default, LogLevel.Error, "Luau", "failed"), 1).FirstLine);
    }

    [Fact]
    public void TheArrowsGoThroughWhatWasTypedAndBackToWhatWasBeingTyped()
    {
        var history = new CommandHistory();
        Assert.Null(history.Older("x"));
        Assert.Null(history.Newer());
        history.Add("one");
        history.Add("two");
        history.Add("two");

        Assert.Equal("two", history.Older("thr"));
        Assert.Equal("one", history.Older("two"));
        Assert.Null(history.Older("one"));
        Assert.Equal("two", history.Newer());
        Assert.Equal("thr", history.Newer());
        Assert.Null(history.Newer());

        for (int i = 0; i < CommandHistory.Capacity + 5; i++)
        {
            history.Add($"line {i}");
        }

        string? line = "";
        int kept = 0;
        while ((line = history.Older("")) is not null)
        {
            kept++;
        }

        Assert.Equal(CommandHistory.Capacity, kept);
    }
}
