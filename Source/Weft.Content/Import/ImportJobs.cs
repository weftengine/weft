using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Weft.Content.Import;

/// <summary>
/// How many pieces of work an import runs at once and how much memory they may hold together: the texture jobs of a model (each decodes an image, makes it smaller, builds its mips and encodes it). The result of an import
/// does not depend on either: the files are the same bytes with one job at a time and with sixteen.
/// </summary>
/// <param name="Parallelism">How many jobs run at once, 1 or more. The default is one less than the processors (the thread that waits is the one left over).</param>
/// <param name="MemoryBudget">The most bytes the jobs in flight may hold together (what they say they need, <see cref="ImportJobs"/>), 1 or more. A job that needs more than all of it runs alone.</param>
public sealed record ImportParallelism(int Parallelism, long MemoryBudget)
{
    /// <summary>The default budget: 1 GiB, which two 4K pictures at a time never come near.</summary>
    public const long DefaultMemoryBudget = 1L << 30;

    /// <summary>The name of the environment variable that sets <see cref="Parallelism"/> for every import of the process (<c>WEFT_IMPORT_JOBS=4</c>).</summary>
    public const string JobsVariable = "WEFT_IMPORT_JOBS";

    /// <summary>The name of the environment variable that sets <see cref="MemoryBudget"/>, in megabytes (<c>WEFT_IMPORT_MEMORY=2048</c>).</summary>
    public const string MemoryVariable = "WEFT_IMPORT_MEMORY";

    /// <summary>
    /// One job less than there are processors (at least 1) and <see cref="DefaultMemoryBudget"/>, unless <see cref="JobsVariable"/> or <see cref="MemoryVariable"/> say otherwise: a machine with little memory asks for fewer, one
    /// with a lot for more. A value that is not a whole number in range is ignored, and said.
    /// </summary>
    public static ImportParallelism Default { get; } = From(Environment.GetEnvironmentVariable);

    /// <summary>The limits <paramref name="variable"/> (the environment, in <see cref="Default"/>) asks for.</summary>
    internal static ImportParallelism From(Func<string, string?> variable)
    {
        int jobs = Math.Max(1, Environment.ProcessorCount - 1);
        long memory = DefaultMemoryBudget;
        if (variable(JobsVariable) is { Length: > 0 } jobsText)
        {
            if (int.TryParse(jobsText, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int value) && value is >= 1 and <= 256)
            {
                jobs = value;
            }
            else
            {
                Weft.Core.Logging.Log.Warn("Content", $"{JobsVariable}={jobsText} is not a number of jobs from 1 to 256: {jobs} are used.");
            }
        }

        if (variable(MemoryVariable) is { Length: > 0 } memoryText)
        {
            if (long.TryParse(memoryText, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out long value) && value is >= 64 and <= 1 << 20)
            {
                memory = value << 20;
            }
            else
            {
                Weft.Core.Logging.Log.Warn("Content", $"{MemoryVariable}={memoryText} is not an amount of megabytes from 64 to 1048576: {memory >> 20} are used.");
            }
        }

        return new ImportParallelism(jobs, memory);
    }
}

/// <summary>
/// Runs the jobs of an import on a few threads with the memory they hold counted: a job names what it needs before it starts and may say it needs less once its input is gone (a decoded 4K picture that has been made
/// smaller), so that the next job starts as soon as there is room. Jobs start in the order they were given, whatever is running; what they make goes to the place that belongs to each, so the order they finish in changes nothing.
/// </summary>
internal sealed class ImportJobs(ImportParallelism limits)
{
    private readonly object _lock = new();
    private long _held;

    /// <summary>The most bytes held at once during <see cref="Run"/>, for tests.</summary>
    public long PeakHeld { get; private set; }

    /// <summary>The most jobs that ran at once during <see cref="Run"/>, for tests.</summary>
    public int PeakRunning { get; private set; }

    private int _running;

    /// <summary>
    /// Runs <paramref name="count"/> jobs. <paramref name="prepare"/> is called on the calling thread, in order, and says what job <c>i</c> needs; <paramref name="run"/> runs it on a thread of its own with a <see cref="Lease"/> it can
    /// shrink. When one throws, no job starts after it, and the others are waited for; the exception of the job with the lowest number is thrown.
    /// </summary>
    /// <typeparam name="TInput">What <paramref name="prepare"/> hands to <paramref name="run"/> (the bytes of the image).</typeparam>
    public void Run<TInput>(int count, Func<int, (TInput Input, long Bytes)> prepare, Action<int, TInput, Lease> run)
    {
        NativeHeap.ReturnBigBlocks();
        using var slots = new SemaphoreSlim(limits.Parallelism);
        var tasks = new List<Task>(count);
        var failures = new SortedDictionary<int, Exception>();
        bool failed = false;
        for (int i = 0; i < count && !Volatile.Read(ref failed); i++)
        {
            int index = i;
            TInput input;
            long bytes;
            try
            {
                (input, bytes) = prepare(i);
            }
#pragma warning disable CA1031 // Kept like a job's: thrown by Run once the jobs that are running are done.
            catch (Exception e)
#pragma warning restore CA1031
            {
                lock (_lock)
                {
                    failures[index] = e;
                }

                break;
            }

            slots.Wait();
            Lease lease = Acquire(bytes);
            if (Volatile.Read(ref failed))
            {
                lease.Dispose();
                slots.Release();
                break;
            }

            tasks.Add(Task.Factory.StartNew(
                () =>
                {
                    try
                    {
                        Enter();
                        run(index, input, lease);
                    }
#pragma warning disable CA1031 // The job's exception is kept and thrown by Run, on the thread that asked.
                    catch (Exception e)
#pragma warning restore CA1031
                    {
                        lock (_lock)
                        {
                            failures[index] = e;
                        }

                        Volatile.Write(ref failed, true);
                    }
                    finally
                    {
                        Leave();
                        lease.Dispose();
                        slots.Release();
                    }
                },
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default));
        }

        Task.WaitAll([.. tasks]);
        if (failures.Count > 0) // every job is done: nothing else writes to it
        {
            Exception first = failures.Values.First();
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
        }
    }

    private void Enter()
    {
        lock (_lock)
        {
            _running++;
            PeakRunning = Math.Max(PeakRunning, _running);
        }
    }

    private void Leave()
    {
        lock (_lock)
        {
            _running--;
        }
    }

    private Lease Acquire(long bytes)
    {
        bytes = Math.Max(1, bytes);
        lock (_lock)
        {
            // A job that needs more than the whole budget waits for the others and runs alone.
            while (_held > 0 && _held + bytes > limits.MemoryBudget)
            {
                Monitor.Wait(_lock);
            }

            _held += bytes;
            PeakHeld = Math.Max(PeakHeld, _held);
        }

        return new Lease(this, bytes);
    }

    private void Give(long bytes)
    {
        lock (_lock)
        {
            _held -= bytes;
            Monitor.PulseAll(_lock);
        }
    }

    /// <summary>The memory a running job holds, as it says: <see cref="Shrink"/> when part of it is free again, and disposed when the job ends.</summary>
    internal sealed class Lease
    {
        private readonly ImportJobs _owner;
        private long _bytes;

        internal Lease(ImportJobs owner, long bytes)
        {
            _owner = owner;
            _bytes = bytes;
        }

        /// <summary>Says the job needs only <paramref name="bytes"/> from now on (not more than it holds): the rest goes to the jobs that wait.</summary>
        public void Shrink(long bytes)
        {
            bytes = Math.Max(1, bytes);
            if (bytes < _bytes)
            {
                _owner.Give(_bytes - bytes);
                _bytes = bytes;
            }
        }

        public void Dispose()
        {
            if (_bytes > 0)
            {
                _owner.Give(_bytes);
                _bytes = 0;
            }
        }
    }
}
