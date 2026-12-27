using System.Collections.Concurrent;
using System.Linq;
using System.Collections.Generic;
using Weft.Core.Logging;
using Xunit;

namespace Weft.Core.Tests;

// Log is process-wide state, so these tests must not run in parallel with each other.
[Collection("Log")]
public class LogTests
{
    private sealed class ListSink : ILogSink
    {
        public ConcurrentQueue<LogEntry> Entries { get; } = new();

        public void Write(in LogEntry entry)
        {
            Entries.Enqueue(entry);
        }
    }

    [Fact]
    public void EntriesReachSinksAtOrAboveTheMinimumLevel()
    {
        var sink = new ListSink();
        Log.AddSink(sink);
        LogLevel previous = Log.MinimumLevel;
        try
        {
            Log.MinimumLevel = LogLevel.Warning;

            Log.Info("Test", "dropped");
            Log.Warn("Test", "kept");
            Log.Error("Test", "kept too");

            Assert.Equal(["kept", "kept too"], sink.Entries.Select(e => e.Message));
            Assert.Equal(LogLevel.Error, sink.Entries.Last().Level);
            Assert.Equal("Test", sink.Entries.First().Category);
        }
        finally
        {
            Log.MinimumLevel = previous;
            Log.RemoveSink(sink);
        }
    }

    [Fact]
    public void RemovedSinksStopReceiving()
    {
        var sink = new ListSink();
        Log.AddSink(sink);
        Log.RemoveSink(sink);

        Log.Error("Test", "nobody listens");

        Assert.Empty(sink.Entries);
    }
}
