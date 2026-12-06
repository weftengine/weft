using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Weft.Core.Logging;
using Weft.Export;

namespace Weft.Editor.Exporting;

/// <summary>What runs an export: <see cref="GameExporter.Export"/>, or a fake in a test.</summary>
/// <param name="options">What to export and where.</param>
/// <param name="log">Told what is being done, one line at a time.</param>
/// <param name="cancellation">Cancelled when the person stops the export.</param>
public delegate ExportResult ExportRun(ExportOptions options, Action<string> log, CancellationToken cancellation);

/// <summary>The step an export is at, as far as the exporter's own lines say (see <see cref="ExportJob.Phase"/>).</summary>
public enum ExportPhase
{
    /// <summary>The output folder is being checked and cleared.</summary>
    Starting,

    /// <summary>The runtime of the target is being copied.</summary>
    CopyingRuntime,

    /// <summary>The game is being copied, imported (a cooked export) and packed.</summary>
    PackingGame,

    /// <summary>The key, the icon and the manifest of the platform are being written.</summary>
    Finishing,

    /// <summary>The export has ended.</summary>
    Ended,
}

/// <summary>What an <see cref="ExportJob"/> did. Built by the worker before the job is marked ended, so the main thread reads it whole.</summary>
/// <param name="Success">The export was made.</param>
/// <param name="Cancelled">The export was stopped; what was written stays in the output folder, marked unfinished.</param>
/// <param name="Error">What stopped it: the exporter's own message, or the unexpected failure's. Null on success and on a cancel.</param>
/// <param name="Result">The exporter's result (the executable, the files); null unless <paramref name="Success"/>.</param>
/// <param name="Bytes">The size of the files of the export, in bytes; 0 unless <paramref name="Success"/>.</param>
/// <param name="Warnings">What the exporter says the person should know: the packs are not encrypted, an icon is too small...</param>
/// <param name="Log">Every line the exporter told, in order, with the key (if one leaked into it) removed.</param>
/// <param name="Elapsed">How long the export took.</param>
/// <param name="Output">The output folder the export was asked for.</param>
public sealed record ExportJobReport(bool Success, bool Cancelled, string? Error, ExportResult? Result, long Bytes, IReadOnlyList<string> Warnings, IReadOnlyList<string> Log, TimeSpan Elapsed, string Output);

/// <summary>
/// Runs an export on a worker thread, so that copying a runtime and packing a game (a Basis encode, a big folder) never stops the editor.
/// <para>
/// <b>Threads.</b> The job is started on the main thread and runs on one worker. They share: (1) the progress fields and the log, written by the worker (the log under a lock) and read by the main thread, (2) the cancel
/// token, the other way, (3) the end: the worker builds the <see cref="Report"/>, publishes it with a volatile write of the state, and the main thread reads it only after it saw the state ended. The worker touches nothing
/// else of the editor: no world, no session, no GPU, no ImGui; it reads and writes files, and nothing else.
/// </para>
/// <para>
/// <b>The importer gate.</b> The caller holds the <see cref="Assets.ImportGate"/> for the job (the exporter reads the game's files and, when cooked, writes the texture cache <c>imported/.cooked</c>; the hot reloader's imports,
/// which write <c>imported/</c>, must not run meanwhile) and the job gives it back from the worker as its last act (<c>release</c>), whatever happened. The game folder is not written to except that cache.
/// </para>
/// <para>
/// <b>The key.</b> It is in <see cref="ExportOptions.Key"/> and goes to the exporter and nowhere else. Every line the exporter tells and every message it fails with passes through <c>redact</c> before it is kept, logged or
/// shown, so a layer that quotes the key still does not leak it.
/// </para>
/// </summary>
#pragma warning disable CA1001 // The token source is owned by the worker, which disposes it when the job ends (the job itself is let go by the dialog).
public sealed class ExportJob
#pragma warning restore CA1001
{
    private const string LogCategory = "Export";

    /// <summary>The most lines the job keeps: a runaway exporter does not grow the memory of the editor.</summary>
    public const int MaxLogLines = 5000;

    private readonly ExportOptions _options;
    private readonly ExportRun _run;
    private readonly Func<string, string> _redact;
    private readonly Func<string, int> _holdBack;
    private readonly object _heldLock = new();
    private string? _held;
    private readonly Action _release;
    private readonly CancellationTokenSource _cancel = new();
    private readonly List<string> _log = [];
    private int _phase;
    private string _current = "";
    private int _state;   // 0 not started, 1 running, 2 ended
    private bool _tokenDisposed;
    private ExportJobReport? _report;
    private Task _task = Task.CompletedTask;

    /// <summary>The job that exports with <paramref name="options"/> through <paramref name="run"/>. <paramref name="release"/> gives the importer gate back once the work is over, whatever happened.</summary>
    /// <param name="options">What to export and where.</param>
    /// <param name="run">The exporter.</param>
    /// <param name="redact">Takes the key out of a text (see <see cref="ExportKey.Redact"/>).</param>
    /// <param name="release">Gives the importer gate back; called by the worker, last.</param>
    /// <param name="holdBack">How many characters at the end of a text are the start of a key (see <see cref="ExportKey.HoldBack"/>); a line that ends so is kept until the next one shows whether the key goes on in it. Null: never.</param>
    public ExportJob(ExportOptions options, ExportRun run, Func<string, string> redact, Action release, Func<string, int>? holdBack = null)
    {
        _holdBack = holdBack ?? (static _ => 0);
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _run = run ?? throw new ArgumentNullException(nameof(run));
        _redact = redact ?? throw new ArgumentNullException(nameof(redact));
        _release = release ?? throw new ArgumentNullException(nameof(release));
    }

    /// <summary>The job is on its way: started and not ended.</summary>
    public bool IsRunning => Volatile.Read(ref _state) == 1;

    /// <summary>The job ended (done, cancelled or failed): <see cref="Report"/> is there.</summary>
    public bool IsEnded => Volatile.Read(ref _state) == 2;

    /// <summary>The step the export is at.</summary>
    public ExportPhase Phase => (ExportPhase)Volatile.Read(ref _phase);

    /// <summary>The fraction of the steps that are done (0 to 1): the phases are not equal in time, so it is a sign of life more than a forecast.</summary>
    public float Fraction => (int)Phase / (float)(int)ExportPhase.Ended;

    /// <summary>The last line the exporter told.</summary>
    public string Current => Volatile.Read(ref _current);

    /// <summary>The output folder the job was asked for.</summary>
    public string Output => _options.OutputFolder;

    /// <summary>What happened; null until <see cref="IsEnded"/>.</summary>
    public ExportJobReport? Report => IsEnded ? Volatile.Read(ref _report) : null;

    /// <summary>The worker's task, for tests and for waiting at shutdown.</summary>
    public Task Completion => _task;

    /// <summary>The log lines from number <paramref name="from"/> on (a copy, so the main thread draws it while the worker adds to it).</summary>
    public IReadOnlyList<string> LogFrom(int from)
    {
        lock (_log)
        {
            return from >= _log.Count ? [] : [.. _log.Skip(from)];
        }
    }

    /// <summary>How many lines the log has.</summary>
    public int LogCount
    {
        get
        {
            lock (_log)
            {
                return _log.Count;
            }
        }
    }

    /// <summary>Starts the worker. Once.</summary>
    public void Start()
    {
        if (Interlocked.CompareExchange(ref _state, 1, 0) != 0)
        {
            throw new InvalidOperationException("The job was started already.");
        }

        _task = Task.Factory.StartNew(Work, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    /// <summary>Asks the export to stop at the next step (see <see cref="GameExporter.Export"/>): a step that has begun runs to its end, and what was written stays.</summary>
    public void Cancel()
    {
        lock (_cancel)
        {
            if (!_tokenDisposed)
            {
                _cancel.Cancel();
            }
        }
    }

    /// <summary>Waits for the job to end, up to <paramref name="timeout"/>; true when it did.</summary>
    public bool Wait(TimeSpan timeout) => _task.Wait(timeout);

    /// <summary>The phase a line of the exporter says is next, or null when it says nothing about it.</summary>
    internal static ExportPhase? PhaseAfter(string line)
    {
        if (line.StartsWith("Exporting ", StringComparison.Ordinal))
        {
            return ExportPhase.CopyingRuntime;
        }

        if (line.StartsWith("Copied ", StringComparison.Ordinal) || line.StartsWith("Imported ", StringComparison.Ordinal))
        {
            return ExportPhase.PackingGame;
        }

        if (line.StartsWith("Packed ", StringComparison.Ordinal) || line.StartsWith("Cooked ", StringComparison.Ordinal))
        {
            return ExportPhase.Finishing;
        }

        return null;
    }

    /// <summary>
    /// Takes a line of the exporter. The key is taken out of it (<c>redact</c>), and also out of a key that is split over two lines or more: a line that ends with the first characters of the key is kept back until the next line
    /// arrives (or the export ends), and when the two put together hold the key they are one line, with the key taken out. Any other line is kept at once.
    /// </summary>
    private void Tell(string line)
    {
        lock (_heldLock)
        {
            string current = line;
            if (_held is { } held)
            {
                _held = null;
                string joined = held + current;
                if (_redact(joined) != joined || _holdBack(joined) > current.Length)
                {
                    current = joined;   // the key was split between the two lines, or the whole of this one is a part of it (it goes on in the next)
                }
                else
                {
                    Keep(_redact(held));
                }
            }

            if (_holdBack(current) > 0)
            {
                _held = current;
            }
            else
            {
                Keep(_redact(current));
            }
        }
    }

    /// <summary>Lets go of a line that was kept back: the export is over, so nothing follows it.</summary>
    private void FlushHeld()
    {
        lock (_heldLock)
        {
            if (_held is { } held)
            {
                _held = null;
                Keep(_redact(held));
            }
        }
    }

    private void Keep(string text)
    {
        lock (_log)
        {
            if (_log.Count < MaxLogLines)
            {
                _log.Add(text);
            }
        }

        Volatile.Write(ref _current, text);
        if (PhaseAfter(text) is { } phase && (int)phase > Volatile.Read(ref _phase))
        {
            Volatile.Write(ref _phase, (int)phase);
        }

        Log.Info(LogCategory, text);
    }

    /// <summary>The worker's body. Nothing may escape it: a worker that throws would end the process.</summary>
    private void Work()
    {
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        ExportResult? result = null;
        string? error = null;
        bool cancelled = false;
        bool finished = false;
        long bytes = 0;
        try
        {
            result = _run(_options, Tell, _cancel.Token);
            bytes = SizeOf(result);
            finished = true;
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
            finished = true;
            Log.Info(LogCategory, "The export was cancelled.");
        }
        catch (ExportException e)
        {
            error = _redact(e.Message);
            finished = true;
            Log.Error(LogCategory, $"The export failed: {error}");
        }
#pragma warning disable CA1031 // The worker's last line of defence: whatever went wrong is the report's error, and the editor goes on.
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            error = _redact(e.Message);
            finished = true;
            Log.Error(LogCategory, $"The export stopped: {error}");
        }
#pragma warning restore CA1031
        finally
        {
            // An exception nothing above handles (out of memory) must not read as a success.
            if (!finished)
            {
                error = "The export ended unexpectedly.";
            }

            FlushHeld();
            IReadOnlyList<string> lines = LogFrom(0);
            IReadOnlyList<string> warnings = result is null ? [] : [.. result.Warnings.Select(_redact)];
            ExportResult? shown = result is not null && error is null ? new ExportResult(result.Executable, result.GameRoot, result.Files, warnings) : null;
            Volatile.Write(ref _report, new ExportJobReport(shown is not null, cancelled, error, shown, bytes, warnings, lines, System.Diagnostics.Stopwatch.GetElapsedTime(started), _options.OutputFolder));
            Volatile.Write(ref _phase, (int)ExportPhase.Ended);
            Volatile.Write(ref _current, "");
            lock (_cancel)
            {
                _tokenDisposed = true;
                _cancel.Dispose();
            }

            Volatile.Write(ref _state, 2);   // published after the report: the main thread reads the report only once it sees this
            _release();                      // the importer gate: given back last, so nothing that sees it free can still be running
        }
    }

    /// <summary>The bytes of the files an export made, under its output folder; what cannot be measured counts nothing.</summary>
    private long SizeOf(ExportResult result)
    {
        long total = 0;
        string root = Path.GetFullPath(_options.OutputFolder);
        foreach (string file in result.Files)
        {
            try
            {
                total += new FileInfo(Path.Combine(root, file.Replace('/', Path.DirectorySeparatorChar))).Length;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                // A file that cannot be measured is not worth failing an export that was made.
            }
        }

        return total;
    }
}
